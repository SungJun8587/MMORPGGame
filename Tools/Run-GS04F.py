"""Offline GS04 regression gate, Python 3.8+, no production DB/network tests."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET
from datetime import datetime, timezone

ROOT = Path(__file__).resolve().parent.parent
PROPS = ["-p:SkipXlsxGeneration=true", "-p:CoreIsolatedOutput=true"]
CLASSES = {"ShutdownSaveTests": 5, "AutoSaveScheduleTests": 7, "RecoveryTests": 8,
           "RecoveryJournalTests": 7, "RecoveryFaultTests": 4}
F_METHODS = ("WrongZoneRecordPreventsStartupWithoutChangingEvidence",
             "ArchiveCollisionDoesNotDiscardPendingEvidence",
             "DifferentRevisionsStayIndependentAcrossRepeatedOpen",
             "BurstRecoveryRecordsAreReopenedAndPartiallyArchivedExactly")
SOURCES = {".cs", ".csproj", ".sln", ".props", ".targets", ".xlsx", ".sql"}
SKIP = {"bin", "obj", ".git", ".vs", "logs", "testresults", "recovery", "packages"}


def utc():
    return datetime.now(timezone.utc).isoformat()


def sha(p):
    h = hashlib.sha256()
    with p.open("rb") as f:
        for block in iter(lambda: f.read(1024 * 1024), b""):
            h.update(block)
    return h.hexdigest()


def check_manifest(root):
    # Later stages replace older entries; do not erroneously compare D against B.
    expected = {}
    for stage in "BCDEF":
        manifest = root / "Docs" / ("GS04" + stage + "_Manifest.json")
        doc = json.loads(manifest.read_text(encoding="utf-8-sig"))
        if doc["format"] != "GS04" + stage + "-1":
            raise ValueError("Unexpected manifest format: " + stage)
        for item in doc["files"]:
            rel = Path(item["path"])
            if rel.is_absolute() or ".." in rel.parts:
                raise ValueError("Unsafe manifest path")
            expected[rel] = item["sha256"]
    bad = [rel.as_posix() for rel, digest in expected.items()
           if not (root / rel).is_file() or sha(root / rel) != digest]
    if bad:
        raise ValueError("Patch files missing/changed: " + ", ".join(bad))
    return len(expected)


def fingerprint(root):
    files = {}
    for base in (root / "GameServer", root / "Library" / "Core"):
        if not base.is_dir():
            raise ValueError("Missing source directory: " + str(base))
        for current, dirs, names in os.walk(base):
            dirs[:] = [d for d in dirs if d.lower() not in SKIP]
            for name in names:
                p = Path(current) / name
                if p.suffix.lower() in SOURCES:
                    files[p.relative_to(root).as_posix()] = sha(p)
    p = root / "SharedPackages.props"
    files[p.relative_to(root).as_posix()] = sha(p)
    if not any(k.endswith("/BattleZone.cs") for k in files):
        raise ValueError("ZoneServer source missing")
    return {"count": len(files), "sha256": hashlib.sha256(
        json.dumps(files, sort_keys=True, separators=(",", ":")).encode()).hexdigest(), "files": files}


def validate_trx(path):
    root = ET.parse(path).getroot()
    c = root.find(".//{*}Counters")
    if c is None:
        raise ValueError("TRX counters absent")
    total, executed, passed = (int(c.attrib[k]) for k in ("total", "executed", "passed"))
    if not total or total != executed or executed != passed or any(
            int(c.attrib.get(k, "0")) != 0 for k in
            ("failed", "error", "timeout", "aborted", "notExecuted", "inconclusive", "disconnected", "passedButRunAborted")):
        raise ValueError("TRX includes missing, skipped, failed or incomplete tests")
    results = root.findall(".//{*}UnitTestResult")
    if len(results) != total or any(r.attrib.get("outcome") != "Passed" for r in results):
        raise ValueError("TRX result list incomplete")
    names = [r.attrib.get("testName", "") for r in results]
    counts = {k: sum(("." + k + ".") in n or n.startswith(k + ".") for n in names) for k in CLASSES}
    if any(counts[k] < CLASSES[k] for k in counts):
        raise ValueError("GS04 regression coverage missing: " + str(counts))
    for method in F_METHODS:
        if not any(n.endswith("." + method) for n in names):
            raise ValueError("Missing GS04F case: " + method)
    return {"total": total, "executed": executed, "passed": passed, "classes": counts, "trx_sha256": sha(path)}


def run_child(root, out, name, cmd, timeout):
    start = time.monotonic()
    # No test DB credentials are needed by the selected offline test project.
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("GS01DA_", "GS01CH_", "GS04E_RECOVERY_"))}
    with (out / (name + ".log")).open("wb") as log:
        kwargs = {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt" else {"start_new_session": True}
        p = subprocess.Popen(cmd, cwd=root, stdout=log, stderr=subprocess.STDOUT, env=env, **kwargs)
        try:
            rc = p.wait(timeout=timeout)
        except (subprocess.TimeoutExpired, KeyboardInterrupt):
            if os.name == "nt":
                subprocess.run(["taskkill.exe", "/PID", str(p.pid), "/T", "/F"], stdout=log, stderr=subprocess.STDOUT, timeout=30)
            else:
                try:
                    os.killpg(p.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            p.wait(timeout=30)
            raise
    result = {"exitCode": rc, "elapsedMs": round((time.monotonic() - start) * 1000),
              "log": name + ".log", "logSha256": sha(out / (name + ".log"))}
    if rc:
        result["status"] = "Failed"
    else:
        result["status"] = "Passed"
    return result


def write_report(out, report):
    tmp = out / "run-status.tmp"
    with tmp.open("w", encoding="utf-8") as f:
        json.dump(report, f, indent=2, ensure_ascii=False)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, out / "run-status.json")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--timeout", type=int, default=900, help="seconds per build/test step")
    ap.add_argument("--preflight-only", action="store_true")
    args = ap.parse_args()
    if not 60 <= args.timeout <= 3600:
        ap.error("timeout must be 60..3600")
    out = ROOT / "Logs" / "GS04F" / (datetime.now().strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:8])
    out.mkdir(parents=True, exist_ok=False)
    report = {"format": "GS04F-1", "status": "Running", "startedUtc": utc(), "steps": {},
              "operationalReadinessVerified": False}
    write_report(out, report)
    print("Report:", out, flush=True)
    result = 1
    try:
        report["manifestFiles"] = check_manifest(ROOT)
        before = fingerprint(ROOT)
        report["sourceBefore"] = before
        write_report(out, report)
        if args.preflight_only:
            report["status"] = "PreflightOnly"
            result = 2
        else:
            dotnet = shutil.which("dotnet")
            if not dotnet:
                raise RuntimeError("dotnet SDK unavailable")
            commands = [
                ("sdk", [dotnet, "--info"]),
                ("serverBuild", [dotnet, "build", "GameServer/Game.sln", "-c", "Release"] + PROPS),
                ("zoneRegression", [dotnet, "test", "GameServer/Tests/GS03LR3/Game.Server.GS03LR3.Tests.csproj",
                    "-c", "Release", "--results-directory", str(out), "--logger",
                    "trx;LogFileName=zoneRegression.trx", "--blame-hang-timeout", "4m", "--blame-hang-dump-type", "none"] + PROPS)
            ]
            for name, cmd in commands:
                print("Running:", name, flush=True)
                report["steps"][name] = {"status": "Running"}
                write_report(out, report)
                report["steps"][name] = run_child(ROOT, out, name, cmd, args.timeout)
                write_report(out, report)
                if report["steps"][name]["exitCode"]:
                    raise RuntimeError(name + " failed; see log")
            report["testEvidence"] = validate_trx(out / "zoneRegression.trx")
            after = fingerprint(ROOT)
            report["sourceAfter"] = after
            if before != after:
                raise RuntimeError("Source inputs changed while tests ran")
            check_manifest(ROOT)
            report["status"] = "OfflineRegressionPassed"
            result = 0
    except (Exception, KeyboardInterrupt) as e:
        report["status"] = "Failed"
        report["error"] = type(e).__name__ + ": " + str(e)
        for step in report["steps"].values():
            if step["status"] == "Running":
                step["status"] = "InterruptedOrFailed"
        print(report["error"], file=sys.stderr)
    finally:
        report["finishedUtc"] = utc()
        write_report(out, report)
        print("Status:", report["status"], flush=True)
    return result


if __name__ == "__main__":
    sys.exit(main())
