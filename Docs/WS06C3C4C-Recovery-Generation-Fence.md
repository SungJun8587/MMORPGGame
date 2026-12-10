# WS06C-3C-4C — Recovery registration generation fence

RecordAsync now requires a trusted ProducerIdentity matching the immutable record. It locks the producer row in the same ReadCommitted transaction as insertion and exact duplicate verification. Rotation through AdvanceProducerAsync serializes on that row. Missing/stale identity fails closed; disposal rolls back uncommitted work. A commit response loss requires retry with the same recovery ID while still current. Historical records remain evidence only.

No automatic producer provisioning, runtime queue wiring, lease, account/player mutation fence or automatic recovery is enabled. A caller must obtain identity from a trusted provisioning authority; identity alone is not authentication. Older binaries do not enforce this guard. Keep experimental flags disabled. No new schema required beyond 026 and 028.

## Integration test plan (not executed)
- Current producer inserts; exact replay succeeds; conflicting payload fails without overwrite.
- Missing producer, stale epoch, wrong instance and mismatched caller identity reject.
- Hold producer row lock in one connection, rotate in another; verify registration and rotation serialize in both orders.
- Cancel before commit and retry; simulate lost commit response and retry same ID.
- Verify historical rows remain after rotation and no ownership rows are changed.
- Build both normal and SkipMySql configurations. No SDK or MySQL integration run in this environment.
