# WS06C-3C-4H — Live Redis release verification

Only the opt-in durable account worker changes. Retain the exact in-memory lease object after unavailable replies; stop its renewal supervisor before retrying compare-and-delete. A successful delete or exact-token mismatch is proof at the Lua execution instant, assuming the same authoritative Redis primary and no token reuse. Missing local entry is not proof. No Redis configured is a separate no-lease case. Legacy release remains unchanged.

The SQL phase stays SQL_RELEASED. This patch does not persist tokens, establish cross-restart proof, or reconcile Zone reservations. Do not enable experimental flags. A crash before retirement still requires offline reconciliation. Redis failover rollback is outside this proof model.

Validation plan (not executed): simulate lost DELETE response, unavailable Redis, replacement token, missing entry, wrong account, no Redis, repeated release, shutdown and Redis primary failover. Confirm replacement token is untouched and unavailable results retain the queue. Build both USE_MYSQL and SkipMySql variants.
