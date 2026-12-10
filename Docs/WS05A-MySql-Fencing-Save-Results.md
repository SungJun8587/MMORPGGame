# WS05A — MySQL fencing result propagation

Apply after WS04. Existing schema 019–027 already supplies ownership epochs, revisions, durable ownership, final receipts and producer identity. No migration is added.

The direct IPlayerStore SaveAsync/SaveBatchAsync API previously ignored stale/invalid ownership results. It now throws InvalidOperationException for either result. The explicit result API is unchanged. A mixed batch may commit valid rows before the exception; do not interpret the exception as rollback. DuplicateVersion remains an idempotent result, not proof of identical payload. Existing WriteBehindPlayerStore already rejects stale/invalid results and faults its durable path.

Regression tests: legacy snapshot after versioned save, stale epoch after concurrent ownership claim, mixed batch with valid and stale rows. Existing test also checks wallet and items remain intact. Run Game/GameTest/Persistence.MySql.Tests using its existing test database configuration (disposable DB only). Build Game/Game.sln first. No SDK available in patch environment; tests not executed.

Remaining WS05B: connect durable admission and producer fencing to live Gateway/Zone paths; implement character lease lifecycle, final commit before account release, journal recovery across hosts and ambiguous outcomes. Legacy disconnect currently releases account claim before final persistence; legacy final enqueue is not a commit receipt. Keep ExperimentalOwnershipTransfer disabled and MySQL startup guard enabled. Do not enable production multi-gateway yet. Redis TTL alone is not proof of safe takeover.
