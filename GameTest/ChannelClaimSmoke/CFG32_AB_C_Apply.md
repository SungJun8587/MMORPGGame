# CFG32-A~C: Producer diagnostic startup binding and SQL fencing

## Scope and constraints

HF1-E verified initial producer registration for Group1/Channel1/Gateway101,
Group1/Channel2/Gateway102, Group2/Channel1/Gateway201. This patch builds on
the final HF1-D Writer Coverage sources (including Guard Inventory/Owner and
Shutdown Writer Evidence). It does not change the configured single-active runtime
limit or automatically enable claim diagnostics.

- A: claim-only diagnostic Producer binding consumes the exact preprovisioned
  identity BEFORE opening persistence stores. Any failure retains the durable guards
  and any committed diagnostic run for review. A consumed epoch is not silently reused.
- B: SQL diagnostic writer checks use the same producer row lock and verify the
  exact DB-wide and channel guard owner plus bound run in the transaction. Guard
  replacement or producer rotation rejects subsequent claim/release/proof mutation.
  Current-writer observation also checks this binding, before listeners and at shutdown.
- C: diagnostic channel guard uses the DB-wide guard's owner, not a separately
  generated ID. Creation requires the matching DB-wide row locked in a transaction
  and no previous channel guard. Only a single channel guard is allowed.
- Additional current/future ownership or final receipt provenance blocks epoch
  consumption. No UPDATE/DELETE of producer identities, diagnostic runs or persistent
  startup guards in production code.

The existing diagnostic path does not expose characters or enable full gameplay.
Normal non-diagnostic single-active mode is unchanged. Redis local lease checks
remain in place; SQL guards cannot prove a network-partitioned or non-cooperative
external writer is stopped. No distributed fencing approval, epoch auto-rotation,
live channel handoff, scoped replay or persistent guard release is added. The
remaining CFG32-D~J tests and activation are gated on actual integration validation.

## Apply / build

Extract into K:\GitHub\MMORPGGame over HF1-E with the full relative paths. Stop
all servers and use the same configuration as the successful HF1-E check.

```powershell
cd K:\GitHub\MMORPGGame
dotnet build .\GameServer\GatewayServer\Game.GatewayServer.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Gateway build failed' }
dotnet build .\GameTest\ChannelClaimSmoke\ChannelClaimSmoke.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'ChannelClaimSmoke build failed' }
.\Check-TopologyOffline.bat
```

No new migration, no GameTool Scripts change. Do not reprovision the existing
group DBs. Do not set EnableGroupClaimDiagnostic=true on an operational DB while
epoch reuse/guard release/external fencing are not verified.

## Automatic integration test (recommended)

The existing recovery runner creates a separate `cfg12_test_channel` database
inside its new disposable Compose project, runs the expanded smoke test with
`--initialize-fixture`, and restores its original process environment. Existing
loopback port checks and Compose cleanup are retained.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTest\RecoveryIntegrationTests\Run-RecoveryTests.ps1 -Apply
```

If another process uses test ports 23306/26379, stop or inspect it; do not
overwrite that running instance. This does not connect to game01/game02.

## Manual SQL integration fixture (ChannelClaimSmoke only)

Create an **isolated loopback MySQL 8** fixture DB with a unique name starting
`cfg12_test_` (not game01/game02/account) and a dedicated non-root fixture user.
Apply game schema migrations 001–044 to that fresh DB, NOT managed game DBs.
Set the existing CFG12_TEST_MYSQL environment variable to that test connection
string (never post credentials). All required recovery/guard/producer tables
must start empty. The fixture intentionally leaves its test rows behind.

```powershell
dotnet run --project .\GameTest\ChannelClaimSmoke\ChannelClaimSmoke.csproj -c Release --no-build
```

The updated existing smoke test adds missing/wrong guard cases, exact paired guard,
no second channel under the same owner, simultaneous bind attempts (one epoch
consumption), denial when guard is replaced, admission denial after epoch advances,
and guard preservation. Tests deliberately simulate ownership replacement and
epoch updates **only in the isolated fixture**, never in managed game DBs.

Expected: all PASS lines followed by the smoke summary. The local authoring
environment has no .NET SDK/MySQL/Redis; only static source/call-order checks,
guarded mutation call-site checks, BOM and zip integrity have been performed.
No successful compilation or live server/DB execution is claimed.
