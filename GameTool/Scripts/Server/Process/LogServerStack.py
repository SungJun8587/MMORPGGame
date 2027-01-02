"""Cooperative LogServer supervisor for an EL14 generated plan. No PID-based killing."""
import argparse
import datetime as dt
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import time
import uuid

def require(ok, message):
    if not ok:
        raise ValueError(message)

def read(path):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate JSON key")
            result[key] = value
        return result
    return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique)

def write(path, value):
    temp = path.with_name(path.name + "." + uuid.uuid4().hex + ".tmp")
    try:
        with temp.open("x", encoding="utf-8") as f:
            json.dump(value, f, ensure_ascii=False, indent=2)
            f.flush()
            os.fsync(f.fileno())
        os.replace(temp, path)
    finally:
        temp.unlink(missing_ok=True)

def now():
    return dt.datetime.now(dt.timezone.utc).isoformat()

def plain(path):
    require(not path.is_symlink() and not getattr(path.lstat(), "st_file_attributes", 0) & 0x400,
            "Symlink/reparse point not allowed: " + path.name)
    return path

def load_plan(directory, groups=None):
    directory = Path(directory).absolute()
    plain(directory)
    state = plain(directory / "RunState")
    require(state.is_dir(), "RunState must be a directory")
    entries = read(plain(directory / "LogServer.Plan.json"))
    require(isinstance(entries, list) and entries, "Empty plan")
    scopes, dbnames, jobs = set(), set(), []
    for entry in entries:
        config = entry["collector"]
        gid = config["GroupId"]
        require(type(gid) is int and 0 <= gid <= 2147483647, "Invalid group")
        suffix = "Global" if gid == 0 else f"Group{gid:02d}"
        require(entry["scope"] == suffix and gid not in scopes, "Duplicate or invalid scope")
        scopes.add(gid)
        require(type(entry["enabled"]) is bool, "Invalid enabled flag")
        require(config["Scope"] == ("Global" if gid == 0 else "Group"), "Invalid collector scope")
        require(config["ExpectedDatabase"] == entry["log_database"], "Collector database mismatch")
        require((entry["relay"] is None) == (gid == 0), "Missing or unexpected relay")
        if gid:
            require(entry["relay"]["GroupId"] == gid and entry["relay"]["ExpectedDatabase"] == entry["game_database"],
                    "Relay group/database mismatch")
            require(entry["relay"]["Directory"] == config["Directory"], "Relay directory mismatch")
        for role, conf in (("LogServer", config), ("LogRelay", entry["relay"])):
            if conf is None:
                continue
            db = conf["ExpectedDatabase"]
            require(isinstance(db, str) and re.fullmatch(r"[A-Za-z][A-Za-z0-9_]{0,63}", db)
                    and db.casefold() not in dbnames, "Database role collision")
            dbnames.add(db.casefold())
            expected_env = ("MMORPG_LOGDB_" if role == "LogServer" else "MMORPG_RELAY_") + suffix.upper() + "_CONNECTION"
            require(conf["ConnectionStringEnvironment"] == expected_env, "Unexpected connection environment")
            require(Path(conf["Directory"]).is_absolute(), "Audit root must be absolute")
            name = f"{role}.{suffix}"
            require(Path(conf["StopFile"]) == state / (name + ".stop"), "Unexpected stop path")
            require(read(plain(directory / (name + ".json"))) == conf, "Plan/config differs: " + name)
            if entry["enabled"] and (gid == 0 or groups is None or gid in groups):
                jobs.append((name, role, conf))
    require(0 in scopes and any(name == "LogServer.Global" for name, _, _ in jobs), "Global collector required")
    if groups:
        require(groups <= {conf["GroupId"] for name, _, conf in jobs}, "Group is absent or disabled")
    return state, jobs

def status(state):
    lock = state / "Stack.lock"
    if not lock.exists():
        result = {"state": "Stopped", "note": "No supervisor lock (manual processes not tracked)."}
        try:
            last = read(plain(state / "Stack.last.json"))
            result["last_run"] = last
        except (OSError, TypeError, ValueError):
            pass
        return result
    try:
        token = read(plain(lock))["run"]
        require(re.fullmatch(r"[0-9a-f]{32}", token), "Invalid run ID")
        info = read(plain(state / ("Stack." + token + ".json")))
        require(info["run"] == token, "Status identity mismatch")
        age = (dt.datetime.now(dt.timezone.utc) - dt.datetime.fromisoformat(info["heartbeat"])).total_seconds()
        if not 0 <= age <= 10:
            info["state"] = "Unknown"
            info["note"] = "Stale heartbeat; verify all children before manual recovery."
        return info
    except (OSError, KeyError, ValueError, TypeError):
        return {"state": "Unknown", "note": "Lock exists without trusted status; manual review required."}

def request_stop(state):
    lock = plain(state / "Stack.lock")
    token = read(lock)["run"]
    require(re.fullmatch(r"[0-9a-f]{32}", token), "Invalid run ID")
    # Only this supervisor run sees the request; a new run never inherits it.
    write(state / ("Stack." + token + ".stop"), {"run": token, "requested": now()})

def run(directory, binary, groups=None, launcher="dotnet", interval=0.5):
    state, jobs = load_plan(directory, groups)
    binary = Path(binary).absolute()
    require(binary.is_file(), "LogServer DLL not found")
    for name, _, conf in jobs:
        require(bool(os.environ.get(conf["ConnectionStringEnvironment"], "").strip()), "Missing connection environment: " + name)
    token = uuid.uuid4().hex
    lock = state / "Stack.lock"
    with lock.open("x", encoding="utf-8") as f:
        json.dump({"run": token, "pid": os.getpid()}, f)
        f.flush()
        os.fsync(f.fileno())
    run_dir = state / ("Run." + token)
    children, markers = [], []
    status_file = state / ("Stack." + token + ".json")
    request = state / ("Stack." + token + ".stop")
    stop = False
    failed = False
    def signal_stop(*_):
        nonlocal stop
        stop = True
    old_handlers = {}
    def report(phase):
        write(status_file, {"run": token, "state": phase, "heartbeat": now(),
                            "supervisor_pid": os.getpid(), "children": [
                                {"name": name, "pid": p.pid, "exit_code": p.poll()} for name, p in children]})
    try:
        for sig in (signal.SIGINT, signal.SIGTERM):
            old_handlers[sig] = signal.signal(sig, signal_stop)
        run_dir.mkdir()
        report("Starting")
        for name, role, conf in jobs:
            if stop or request.exists():
                stop = True
                break
            config = dict(conf)
            marker = run_dir / (name + ".stop")
            config["StopFile"] = str(marker)
            cfg = run_dir / (name + ".json")
            write(cfg, config)
            markers.append(marker)
            p = subprocess.Popen([launcher, str(binary), "--config" if role == "LogServer" else "--relay", str(cfg)],
                                 cwd=binary.parent, stdin=subprocess.DEVNULL)
            children.append((name, p))
            report("Starting")
        while not stop:
            if request.exists():
                stop = True
            elif any(p.poll() is not None for _, p in children):
                failed = True
                stop = True
            else:
                report("ProcessesRunning")
                time.sleep(interval)
    except (OSError, ValueError) as exc:
        failed = True
        print("Stack startup/monitor failure:", type(exc).__name__, flush=True)
    finally:
        # Never release the lock while a tracked child is alive. Even if status I/O
        # fails, keep requesting cooperative stop; no forced process termination.
        for sig, handler in old_handlers.items():
            signal.signal(sig, signal_stop)
        for marker in markers:
            try:
                marker.touch(exist_ok=True)
            except OSError:
                failed = True
        while any(p.poll() is None for _, p in children):
            for marker in markers:
                try:
                    marker.touch(exist_ok=True)
                except OSError:
                    failed = True
            try:
                report("Stopping")
            except OSError:
                failed = True
            time.sleep(interval)
        failed = failed or any(p.returncode != 0 for _, p in children)
        try:
            report("Failed" if failed else "Stopped")
            write(state / "Stack.last.json", read(status_file))
            require(read(lock)["run"] == token, "Stack lock changed; refusing cleanup")
            lock.unlink()
        finally:
            for sig, handler in old_handlers.items():
                signal.signal(sig, handler)
    return 1 if failed else 0

def check(directory, binary, groups=None):
    _, jobs = load_plan(directory, groups)
    binary = Path(binary).absolute()
    require(binary.is_file(), "LogServer DLL not found")
    failed = False
    for name, role, conf in jobs:
        if not os.environ.get(conf["ConnectionStringEnvironment"], "").strip():
            print(name + ": missing connection environment", flush=True)
            failed = True
            continue
        print(name + ": read-only DB check", flush=True)
        try:
            result = subprocess.run(["dotnet", str(binary), "--config" if role == "LogServer" else "--relay",
                                     str(Path(directory).absolute() / (name + ".json")), "--check"],
                                    cwd=binary.parent, stdin=subprocess.DEVNULL, timeout=90)
            failed = failed or result.returncode != 0
        except subprocess.TimeoutExpired:
            print(name + ": DB check timed out", flush=True)
            failed = True
    return 1 if failed else 0

def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("command", choices=["validate", "start", "status", "stop", "check"])
    p.add_argument("--plan", required=True, type=Path, help="Generated plan directory")
    p.add_argument("--binary", type=Path)
    p.add_argument("--group", action="append", type=int)
    args = p.parse_args()
    try:
        if args.command in ("start", "check"):
            require(args.binary is not None, "--binary required")
            action = run if args.command == "start" else check
            return action(args.plan, args.binary, set(args.group) if args.group else None)
        if args.command == "validate":
            _, jobs = load_plan(args.plan, set(args.group) if args.group else None)
            print(json.dumps({"jobs": [name for name, _, _ in jobs]}, indent=2))
        else:
            # Stop/status remain available even if operator edits the original plan.
            state = plain(plain(args.plan.absolute()) / "RunState")
            if args.command == "stop":
                request_stop(state)
                print("Cooperative stop requested.")
            else:
                print(json.dumps(status(state), ensure_ascii=False, indent=2))
        return 0
    except (OSError, KeyError, TypeError, ValueError) as exc:
        # Never print a connection string or JSON contents.
        print("LogServer stack command failed:", type(exc).__name__, flush=True)
        return 1

if __name__ == "__main__":
    raise SystemExit(main())
