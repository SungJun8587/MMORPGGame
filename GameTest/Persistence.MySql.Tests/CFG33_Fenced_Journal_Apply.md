# CFG33 — Producer-fenced journal storage integration

## Scope
- GSJF envelope wraps the receipt-capable GSJB packet with server identity, generation and instance ID. Receipt hash v2 binds the writer and transfer to the complete snapshot.
- Producer-aware writes, final receipt checks, reservation and ownership phase changes use the existing MySQL producer schema.
- Fenced startup recovery is proof-only: an exact committed receipt can acknowledge a pending operation; absence of evidence blocks startup and preserves the journal. No external fence is assumed.
- Independent channel adapters test a shared GameDB, including competing reservations, final-save handoff, stale writers, wrong journal openers and commit-before-ACK recovery.
- Existing Gateway/Zone runtime construction is unchanged. This patch does not enable Zone producer admission, cross-channel network gameplay, external fencing, generation rotation in production or production readiness. No migration or GameTool script changes.

## Apply
Back up the working tree and overlay the ZIP on the repository root. Stop all local game server processes. Keep database and Redis environment variables configured.
From the repository root:
```powershell
dotnet build .\GameTest\JournalDoctor\Game.JournalDoctor.csproj -c Release
.\Check-TopologyOffline.bat -IncludeProcessRehearsal
```
The existing recovery runner invokes the SQL persistence fixture; the additional write tests are restricted to the exact isolated recovery database endpoint/user. Check the CFG33 output, all previous checks, and zero failed tests. The fixture prints and retains its temporary journal evidence directory for inspection. Do not delete pending production journals. Older binaries cannot interpret new GSJF records; do not mix binary versions on a fenced journal.
This patch was reviewed statically; .NET, MySQL/Redis and Docker execution must be verified on the user's workstation. A passing fixture is not production approval.
