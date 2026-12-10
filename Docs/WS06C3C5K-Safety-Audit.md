# WS06C-3C-5K — targeted safety audit

Reviewed the startup sequence, offline batch caller references, released and never-exposed replay loops, pending-account gate and integration harness. This is not a full repository audit or a production certification.

## Changes
- Released replay previously returned false after exactly 128 successful commits. Permit one additional locked exhaustion query, but never mutate a 129th record. Add a 128-record regression fixture.
- Build AccountServer, GatewayServer and ZoneServer in Release before launching disposable MySQL/Redis. Check Docker Compose availability and avoid cleanup if infrastructure was never attempted. Increase registry fixture timeout to five minutes for the boundary test.

## Remaining release blockers
- OfflineBatch has only test callers. Do not wire it into startup until old processes, in-flight requests and Redis primary failover are independently fenced. A boolean assertion and SQL producer row lock are not proof of external fencing.
- Startup currently claims guards before OpenStore (which can replay journals), then configures recovery, runs never-exposed replay, pending gate, released replay and reports before listeners. The pending gate is database-wide for SQL claims and is not suitable for rolling multi-Gateway startup.
- Batch commits are per account, not all-or-nothing; old Redis generation loss and incomplete dispatch histories can block recovery. Do not bypass checks or delete ownership manually.
- Existing tests use synthetic registry evidence and scripted Redis responses for offline return. Actual process termination, network ambiguity, Redis failover and complete Zone/Gateway admission/return remain unverified.
- Production experimental ownership and automatic exposed recovery must remain disabled. WS07 activation requires successful builds and real fault-injection tests plus independently enforced fencing.

## Run on Windows
From repository root: `powershell -ExecutionPolicy Bypass -File .\Game\GameTest\RecoveryIntegrationTests\Run-RecoveryTests.ps1`.
Requires .NET 8 SDK, Docker Compose, free loopback ports 23306 and 26379. The harness creates and removes its own disposable Compose project and volumes. No SDK, Docker or PowerShell was available in the patch authoring environment; compilation and tests were not run.
