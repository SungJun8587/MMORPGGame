# WS06C-3C-3C-3C-3Y — Retryable local retirement

After exact durable removal proof, retain process-local proof in the recovery item. Retry local cleanup without repeating MySQL/Redis operations. RouteRetired prevents a second local slot decrement. Remove only exact matching indexes; the character barrier remains until other indexes are retired. Early recovery retains its scheduler record until the character barrier is removed. No account claim or final-save barrier is removed.

Limits: requires the existing serialized failed-entry producer contract and current authenticated link for normal retirement. No restart persistence, disconnected route reconciliation, or activation/final-save recovery. Keep experimental flags disabled. Build and integration tests not run (no dotnet SDK).

Suggested tests: inject failure after route retirement, owned binding removal, pending entry removal, admission ID removal; retry and assert slot decremented once and character barrier retained until completion. Reject replacement indexes and final-save barriers. Test early recovery with and without a sent restore.
