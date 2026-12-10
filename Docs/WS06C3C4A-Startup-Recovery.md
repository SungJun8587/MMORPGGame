# WS06C-3C-4A: read-only restart recovery gate

Opt in by merging `"Recovery": { "RequireCleanStartup": true }` into GatewayServer.Features.json. Existing configuration is not replaced. Default is off. Use only for an externally fenced, offline world, not a rolling multi-gateway start. The guard runs after OpenStore/OpenAccounts and before listeners; it does not prevent earlier journal replay or migrations. It rejects nonempty account claims, non-Released ownership and missing/mismatched ownership references, and fails closed on SQL errors. It does not establish exclusivity or inspect Redis. Existing persistent gateway startup guard remains unchanged and may require manual review before this gate is reached; a failed gate does not clear it.

Use Game/Persistence/Operations/InspectRestartRecovery.sql for read-only inventory. No automatic deletion, phase transition, Redis release or schema migration is introduced. Account owner IDs alone cannot identify a dead gateway. Do not enable experimental ownership transfer.

Validation plan: clean database passes; existing account claim blocks; phase 1–4 blocks; missing version/player or mismatched epoch blocks; unavailable database/missing table/SkipMySql blocks; flag absent preserves existing startup. Test on disposable database with all writers fenced. No runtime tests performed in this environment.
