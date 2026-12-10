# WS06C-3C-3C-3C-3P — Early reservation promotion

The staging helper now consumes the existing early Exposed reservation instead of registering a second reservation. It checks exact client, source, ownership snapshot and both admission indexes under the existing ZoneLock/travelLock order. Enter preparation is one-shot under the admission gate. The early record is removed only after the pending entry exists and packet preparation succeeds. Failed handoff retains the early fence and requests existing cancellation recovery where a correlation exists.

No live entry caller or Redis claim is enabled. Early failures before correlation, disconnected sources, partial retirement and process restart remain unresolved. A failed promotion may retain both early and pending records; the recovery path does not yet retire the early record. Do not enable experimental flags. No .NET build or integration test was performed.

Test plan: reject wrong source, snapshot, session, generation or index; reject duplicate preparation; retain early fence on failed preparation; verify successful handoff removes only the exact early record; verify cancellation and final-save barriers remain intact.
