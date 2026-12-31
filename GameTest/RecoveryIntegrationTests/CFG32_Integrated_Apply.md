# CFG32 integrated recovery verification

## Apply

The ZIP consolidates CFG32 ABC, D, EFG and the integrated restart rehearsal.
Extract at the MMORPGGame repository root, preserving relative paths. Assumes
CFG31 HF1-E and DBM migrations are already applied. It does not change JSON,
database schema, migration history or authentication secrets. No extra project
or one-time cleanup script is needed.

With Docker Desktop running, open PowerShell at the repository root and run:

    .\Check-TopologyOffline.bat -IncludeRecoveryTests

The wrapper prompts for missing configured secrets without echoing them.
It builds readiness, gracefully stops the supervised stack, checks that no
standalone servers remain, runs the isolated complete recovery suite (Release
server builds, Docker MySQL/Redis on 23306/26379, existing tests plus new
route restart tests), then performs all configured route previews and read-only
managed DB/Redis observations. Stop on any failure; do not clear persistent guards.

Alternative for the isolated suite only:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTest\RecoveryIntegrationTests\Run-RecoveryTests.ps1 -Apply

## What is covered

- Existing exact producer/owner binding and stale epoch admission.
- Two diagnostic claim/release/rebind cycles per G1/C1/GW101, G1/C2/GW102 and
  G2/C1/GW201. Group 1 shares one disposable MySQL database; group 2 has its own.
- Real Redis lease acquire/release with unique fixture namespace, group-level
  account sharing and independent group scope.
- SQL fixture-only transaction: current producer/paired guards and completed
  never-exposed evidence; advance epoch and remove paired guards atomically;
  reject wrong owner, active ownership, missing proof, exposed history, instance
  reuse and concurrent duplicate rotation. Historical evidence stays intact.
- Gateway journal reservation under Group-XX/Channel-XX/Gateway-N;
  empty only, no aliases, no deletion, no replay, no write-behind enabled.
- Readiness reports per-route reserved paths and retains earlier evidence.

Expected output: three [CFG32 RESTART FIXTURE PASS] lines, existing test
successes, three [CFG32 ROUTE PASS] lines for the current configuration, and
read-only offline observations passed. The Docker runner removes only its
own randomly named disposable Compose project.

## Boundaries

The new rotation helper rejects all managed DBs and is only called by the
disposable integration harness. The harness owns the writers and Redis keys;
it does not prove an external writer fence. There is no automatic production
guard release, production epoch rotation, gameplay enablement, or actual
Account/Gateway/Zone process restart across all routes. G1/C1-only runtime
restriction and disabled routes remain unchanged. Gateway write-behind is
still prohibited in split mode, and the reservation is not a journal writer.
Do not set EnableGroupClaimDiagnostic or enable additional live channels merely
because these tests pass.

Validation in the packaging environment: source/SQL table references,
ZIP integrity, UTF-8 BOM and paths inspected. .NET SDK, PowerShell, and Docker
are not installed there; compilation and live fixture tests must be run locally.
