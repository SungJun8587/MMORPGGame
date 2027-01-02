"""Foreground, single-host supervisor for the DS07C baseline. Python 3.8+."""
# Resolve shared modules from their consolidated GameTool locations.
import sys as _sys
from pathlib import Path as _Path
_scripts = next(p for p in _Path(__file__).resolve().parents if p.name == "Scripts")
for _relative in ("Server/Configuration", "Server/Data", "Server/Deployment", "Server/Process", "Client/Data/Manifest", "Client/Deployment/Patch"):
    _directory = str(_scripts / _relative)
    if _directory not in _sys.path:
        _sys.path.insert(0, _directory)

import argparse, contextlib, json, os, re, signal, socket, subprocess, sys, time, uuid
from pathlib import Path
from server_data_bundle import verify, no_links
from server_config_bundle import ROLES

ORDER = ('AccountServer','GatewayServer','ZoneServer','PatchServer')
PORTS = {'AccountServer': (7443,), 'GatewayServer': (7000,7100), 'ZoneServer': (), 'PatchServer': (5080,)}

def write_new(path, value):
    with os.fdopen(os.open(path, os.O_WRONLY|os.O_CREAT|os.O_EXCL, 0o600),'w') as f:
        json.dump(value,f); f.flush(); os.fsync(f.fileno())

def read(path):
    no_links(path)
    return json.loads(path.read_text())

@contextlib.contextmanager
def lock(path):
    # Persistent lock file: never unlink it, even after release.
    if path.exists(): no_links(path)
    with open(path,'a+b') as f:
        if os.name=='nt':
            import msvcrt
            if not f.seek(0,2): f.write(b'0'); f.flush()
            f.seek(0); msvcrt.locking(f.fileno(),msvcrt.LK_NBLCK,1)
        else:
            import fcntl
            fcntl.flock(f,fcntl.LOCK_EX|fcntl.LOCK_NB)
        yield

def check_ports(role):
    for port in PORTS[role]:
        with socket.socket() as s:
            if os.name=='nt': s.setsockopt(socket.SOL_SOCKET,socket.SO_EXCLUSIVEADDRUSE,1)
            s.bind(('127.0.0.1',port))

def command(root,role):
    base=root/role/('Game.'+role+('.exe' if os.name=='nt' else ''))
    no_links(base)
    if not base.is_file(): raise ValueError('Missing apphost')
    return [str(base)]

def state_dir(root):
    no_links(root)
    p=root/'.server-process'; p.mkdir(mode=0o700,exist_ok=True); no_links(p)
    if os.name!='nt' and p.stat().st_mode&0o077: raise ValueError('State directory must be private')
    return p

def stdout_log_directories(root, role, state):
    # State receipts stay private and independent of log configuration.
    candidates = (root / role / "Config" / "ServerDefaults.json", root / "Config" / "ServerDefaults.json")
    cfg = next((p for p in candidates if p.is_file()), None)
    if cfg is None:
        return [state]
    no_links(cfg)
    data = json.loads(cfg.read_text(encoding="utf-8-sig"))
    def lower(value):
        if not isinstance(value, dict):
            raise ValueError("Logging settings must be objects")
        return {k.lower(): v for k, v in value.items()}
    data = lower(data)
    common = lower(data.get("logging", {}))
    override = lower(lower(data.get(role.lower(), {})).get("logging", {}))
    if not common and not override:
        return [state]
    settings = {**common, **override}
    if settings.get("enabled") is False or settings.get("fileenabled") is False:
        return [None]
    result = []
    for value in (settings.get("directory", "Logs/GameServer"), settings.get("fallbackdirectory")):
        if not value:
            continue
        expanded = os.path.expandvars(re.sub(r"%([^%]+)%", lambda m: os.environ.get(m.group(1), m.group(0)), value))
        target = root / role / Path(expanded) / "Launcher"
        if target not in result:
            result.append(target)
    return result + [state]


def open_stdout_log(root, role, state, token):
    try:
        targets = stdout_log_directories(root, role, state)
    except (OSError, ValueError, TypeError):
        print("Invalid stdout log settings; using private supervisor state.", file=sys.stderr)
        targets = [state]
    for target in targets:
        if target is None:
            return open(os.devnull, "wb")
        try:
            existing = target
            while not os.path.lexists(existing) and existing != existing.parent:
                existing = existing.parent
            no_links(existing)
            target.mkdir(parents=True, exist_ok=True)
            no_links(target)
            log = target / (token + "." + role + ".log")
            return os.fdopen(os.open(log, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb")
        except (OSError, ValueError):
            print("Stdout log path unavailable; trying alternate.", file=sys.stderr)
    print("No stdout log path available; server output capture disabled for this run.", file=sys.stderr)
    return open(os.devnull, "wb")


def supervise(root,roles):
    state=state_dir(root)
    with lock(state/'manager.lock'):
        marker=state/'active.json'
        if os.path.lexists(marker): raise ValueError('Unresolved previous run; inspect processes and recovery before clearing active.json')
        verify(root)
        for role in roles: check_ports(role); command(root,role)
        token=uuid.uuid4().hex
        request=state/(token+'.stop')
        write_new(marker,{'token':token,'roles':roles,'supervisor':os.getpid()})
        children=[]; stopping=False; failed=False
        def stop_signal(*_):
            nonlocal stopping
            stopping=True
        old={s:signal.signal(s,stop_signal) for s in (signal.SIGINT,signal.SIGTERM)}
        shutdown_unconfirmed=False
        readiness={}
        exits={}
        try:
            for role in roles:
                if stopping or request.exists(): break
                with open_stdout_log(root,role,state,token) as out:
                    child=subprocess.Popen(command(root,role),cwd=root/role,stdin=subprocess.DEVNULL,stdout=out,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name=='nt' else 0,start_new_session=os.name!='nt')
                children.append((role,child))
                write_new(state/(token+'.'+role+'.json'),{'pid':child.pid,'role':role})
                # TCP listener readiness only; Zone has no listener in this baseline.
                deadline=time.monotonic()+30
                while True:
                    if any(c.poll() is not None for _,c in children): raise RuntimeError('Server exited during startup')
                    if stopping or request.exists(): break
                    if PORTS[role]:
                        try:
                            for port in PORTS[role]:
                                with socket.create_connection(('127.0.0.1',port),timeout=.3): pass
                            break
                        except OSError: pass
                    elif time.monotonic()>=deadline-28: break
                    if time.monotonic()>=deadline: raise RuntimeError('Listener readiness timeout')
                    time.sleep(.2)
                readiness[role] = "tcp-only" if PORTS[role] else "process-only"
            if any(c.poll() is not None for _,c in children): failed=True
            while not stopping and not request.exists():
                if any(c.poll() is not None for _,c in children): failed=True; break
                time.sleep(.25)
        except Exception:
            failed=True
            print('Startup/supervision failed; see private logs.',file=sys.stderr)
        finally:
            # Gateway must drain while Zone and Account remain available.
            for role in ('GatewayServer','ZoneServer','AccountServer','PatchServer'):
                for name,c in children:
                    if name!=role: continue
                    if c.poll() is None:
                        try:
                            c.send_signal(signal.CTRL_BREAK_EVENT if os.name=='nt' else signal.SIGTERM)
                            c.wait(timeout=60)
                        except (OSError,subprocess.TimeoutExpired):
                            print('Shutdown unconfirmed: '+role+'; leaving dependencies running.',file=sys.stderr)
                            shutdown_unconfirmed=True
                            break
                    if c.returncode!=0:
                        failed=True
                        if role=='GatewayServer': shutdown_unconfirmed=True
                if shutdown_unconfirmed: break
            for s,h in old.items(): signal.signal(s,h)
            for role,c in children:
                exits[role]=c.poll()
            result={'token':token,'roles':list(roles),'readiness':readiness,
                    'exitCodes':exits,'processShutdownClean':not failed and not shutdown_unconfirmed,
                    'restartAuthorized':False,'storageProof':'not independently verified'}
            write_new(state/(token+'.result.json'),result)
            if not failed and not shutdown_unconfirmed:
                marker.unlink()
                if request.exists(): request.unlink()
        return 2 if shutdown_unconfirmed else int(failed)

def main():
    p=argparse.ArgumentParser(description=__doc__); p.add_argument('action',choices=('run','stop','status','restart')); p.add_argument('--root',required=True); p.add_argument('--role',choices=(*ROLES,'All'),default='All'); a=p.parse_args()
    root=Path(a.root).absolute(); state=state_dir(root)
    if a.action=='restart':
        raise ValueError('Automatic restart disabled: independent Redis, journal and fencing proof required')
    if a.action=='run': return supervise(root,ORDER if a.role=='All' else (a.role,))
    if a.role!='All': raise ValueError('Stop/status address the entire managed run')
    marker=state/'active.json'
    if not marker.exists(): print('No recorded managed run'); return 0
    info=read(marker); token=info['token']
    if uuid.UUID(hex=token).hex!=token: raise ValueError('Invalid run token')
    if a.action=='status':
        print(json.dumps(info)); print('Recorded run only; not proof of liveness or readiness.'); return 0
    try: write_new(state/(token+'.stop'),{'token':token})
    except FileExistsError: pass
    print('Stop requested; wait for supervisor exit and inspect logs.'); return 0

if __name__=='__main__':
    try: sys.exit(main())
    except Exception as e:
        print('Process manager refused operation: '+type(e).__name__,file=sys.stderr); sys.exit(1)
