# DS07D — foreground process supervisor

Merge DS07A binaries and DS07C configuration/data into a fresh private deployment root before use. Run from a separate terminal using Python 3.8+:

```
python GameTool/Scripts/Server/Process/GameServerProcess.py run --root C:/Deploy/Servers
python GameTool/Scripts/Server/Process/GameServerProcess.py status --root C:/Deploy/Servers
python GameTool/Scripts/Server/Process/GameServerProcess.py stop --root C:/Deploy/Servers
```

Run remains in the foreground. `--role PatchServer` (or another role) selects one server, but the entire root must pass DS07C baseline validation. Only one managed run per root. Stop/status target that run. Restart is stop, wait for successful supervisor exit, then run again; no automatic restart or force kill. Use a dedicated console on Windows; do not close it. Windows CTRL_BREAK delivery requires shared console and must be tested on target OS. POSIX uses SIGTERM. Never run against a root with unmanaged processes. Port checks are advisory, not ownership or application readiness proof. Zone startup is a short survival check, not registration verification. PatchStore, database, TLS certificate and runtime must be prepared independently.

Gateway stops first to preserve Zone transport during final saves, then Zone, Account, Patch. Source GatewayServerMain.Stop explicitly drains while Zone transport is alive. A zero exit code does not prove all saves completed: inspect shutdown diagnostics and recovery state before restart. Gateway singleton recovery may require manual intervention. No automatic fencing, lock deletion or ownership release.

State/logs are under `.server-process`; protect with Windows ACL or private POSIX directory. Logs may contain sensitive data. No log rotation. `active.json` remains on failure or interrupted supervisor. Do not remove it until an administrator has confirmed all child processes are gone and reviewed persistence/recovery. A recorded PID is informational only; the tool never signals a PID loaded from disk. On shutdown timeout, the supervisor exits nonzero and leaves remaining dependencies running for manual recovery. A crash between spawn and recording PID may leave an unmanaged process. No protection against privileged concurrent filesystem modifications or manual server launches. No production readiness guarantee.

Tests: `python GameTool/Scripts/Server/Process/Test-GameServerProcess.py` uses a synthetic POSIX child and mocks DS07C validation. Windows signals, actual .NET startup, database and end-to-end saves remain untested.
