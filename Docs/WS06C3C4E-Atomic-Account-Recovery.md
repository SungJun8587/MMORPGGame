# WS06C-3C-4E
Opt-in account recording path only. Apply migration 029 after 028. Keep flags disabled pending integration tests. RecordAsync remains separate; ReleaseAccountSqlAsync locks producer then exact recovery row, deletes exact old SQL owner and commits phase 1 atomically. Phase 1 is SQL-only evidence; Redis token differs from SQL owner and is not persisted. No Completed state or automatic restart replay. Legacy path unchanged. Memory retirement after best-effort Redis cleanup is not durable completion.

## Integration test checklist (not executed)
- Current producer, pending row, matching account: delete and phase 1 commit.
- Rotate producer before release: reject, preserve account and phase.
- Rotate concurrently: serialize on producer row.
- Rollback after delete before phase update: both changes rolled back.
- Lost commit reply: retry phase 1, never delete a replacement owner.
- Different owner: preserve replacement; old owner absent permits phase 1.
- Missing or mismatched recovery identity: reject.
- Redis unavailable: phase remains 1, no completion assertion.
- Migration replay: no duplicate columns.
- Crash before RecordAsync: unresolved gap; no automatic reclaim.
