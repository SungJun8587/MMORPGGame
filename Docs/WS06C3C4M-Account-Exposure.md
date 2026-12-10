# WS06C-3C-4M — Account exposure

Migration 031 adds a nullable monotonic marker: NULL = unknown (legacy), 0 = acquisition recorded but no admission intent, 1 = possible exposure. Never backfill old rows to 0. All new atomic acquisitions explicitly write 0. Admission awaits a fenced transaction before any legacy or experimental admission branch; no database I/O under application locks. The transaction locks producer, exact recovery row, exact account owner in that order. Repeated marking is idempotent. A failed/ambiguous commit blocks admission. Existing in-memory exposure and final-save guards remain unchanged. A marker may be set even if entry fails or disconnects before dispatch. It is not proof of actual exposure or permission to release. No automatic recovery is added. Account recording now requires World.RetainExposedClaims; keep experimental flags disabled. Legacy exposed claims can remain blocked pending manual recovery. External fencing still required; generation can rotate after the transaction.

## Verification plan (not executed)
- Apply 031 twice; existing rows remain NULL; new atomic acquisition sets 0.
- Successful admission marks 1 before any state/restore/entry packet or ownership reservation.
- Retry admission with 1; marker stays 1. Wrong owner, stale producer, missing row, NULL marker, SQL failure: no admission.
- Disconnect before/during/after marking; no stale client admission; exact owner release remains guarded by existing paths.
- Kill after commit before dispatch; marker remains 1; startup guard blocks unresolved claims.
- Disabled recording preserves prior behavior. Build with and without USE_MYSQL; run MySQL/Redis integration and concurrent generation rotation tests before activation.
