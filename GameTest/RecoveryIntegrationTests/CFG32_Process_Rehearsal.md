# CFG32 actual diagnostic process lifecycle rehearsal

## Apply
Extract this delta at the MMORPGGame repository root after the CFG32 Integrated
Recovery Verification Patch. No managed configuration, schema or migration
changes. The existing Check-TopologyOffline.bat forwards the new switch.

Run from repository root:
    .\Check-TopologyOffline.bat -IncludeProcessRehearsal

Prerequisites: Docker Desktop, .NET SDK, generated GameData directory, existing
valid local HTTPS development certificate (dotnet dev-certs https --check),
no other game server, unused ports 23306,26379,17443,15080,17000,17100,17001,
17101,17020,17120. No certificate is created or trusted by this script.

The switch also runs the previous isolated recovery tests, builds Release
servers and performs final read-only managed DB/Redis checks. The live-process
rehearsal starts actual AccountServer, GatewayServer and ZoneServer executables
using one active diagnostic route at a time:
* g1/c1/gw101 twice
* g1/c2/gw102 twice
* g2/c1/gw201 twice

A separate central test AccountDB and two test GameDBs are provisioned inside
the runner-owned Compose project. Group 1 shares one test GameDB; Group 2 has
its own. The two channels in Group 1 share a group Redis DB, group 2 has its own.
All endpoints and credentials are fixture-specific. Configuration is generated
under GameServer/Runtime/TopologyRehearsal/<compose-project>. The shared
ScopedRecovery directory and producer rows survive both cycles.

Each cycle validates the actual process readiness receipts, checks that the
owned Account and Gateway listeners are loopback and use the expected ports,
waits five seconds, requests ordered graceful shutdown, verifies every
shutdown receipt and the diagnostic producer/guard owner. After all game
processes exit, the fixture helper verifies empty group Redis and atomically
advances the exact epoch and clears paired fixture guards only. Old epoch
admission is checked again. The result is written to the retained run evidence.
Successful output has six [PROCESS RESTART PASS] lines, one
[PROCESS REHEARSAL PASS] line, and successful Docker cleanup and OfflineCheck.

If the test fails after entering process rehearsal, the runner deliberately
retains its Compose project and evidence. Do not delete guards, kill processes,
or bring down the test DB while a server is running. The console prints the
Compose project name and evidence path for diagnosis. Retained containers can
be removed after confirming all test servers ended and after evidence review;
never run a broad Docker prune. The managed configuration is not edited.

## Boundary
This is actual sequential process startup/restart in diagnostic mode, not
actual player gameplay, load certification or concurrent channel operation.
It does not enable live transfer, journal write-behind, scoped replay,
production epoch rotation, or managed guard release. Managed runtime remains
G1/C1 only. The prior fixture-only producer rotation remains restricted to
dedicated databases on loopback test port and no runtime caller uses it.

Static review and ZIP/BOM checks performed. .NET SDK, Windows PowerShell and
Docker are unavailable in the packaging environment; the new real-process
test is not claimed to have passed. Run the command locally and retain the
output.
