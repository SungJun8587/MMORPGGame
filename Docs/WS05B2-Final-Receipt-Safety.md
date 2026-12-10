# WS05B-2 — final receipt and release safety (partial)

Apply after WS05B1 at the project root. No schema changes.

- SQL claim deletion must affect exactly one row before Redis release. SQL failure or zero rows retains the Redis supervisor; operator recovery may be necessary. A lost SQL response can therefore retain a lease even if deletion committed.
- Owned final completion rechecks the durable exact-payload receipt before retirement and ACK. This adds a DB read and can defer ACK during an outage. Existing receipt retry behavior remains.
- Legacy live admission does not issue durable ownership transfers. Automatic account release based on final receipt is NOT implemented. Keep ExperimentalOwnershipTransfer disabled; retain startup guard. RetainExposedClaims remains opt-in and can block relogin.

## Required validation (not executed)
1. SQL delete succeeds: Redis release follows.
2. SQL delete fails or returns zero: Redis release is not called.
3. Old owner cannot delete new SQL owner.
4. Owned final receipt absent or query fails: no retirement or ACK.
5. Exact receipt present: existing binding and source checks still apply.
6. Verify shutdown, retry, and normal legacy login behavior.

No .NET SDK available in this environment.
