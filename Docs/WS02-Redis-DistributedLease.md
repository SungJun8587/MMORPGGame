# WS02 Redis distributed lease foundation

Apply after WS01. New files only; no runtime wiring, schema changes, or production guard removal.

- Reuse Core.Redis RedisScript and async sender; NOSCRIPT fallback only, no blind retry.
- Fresh UUID per acquisition object; compare-and-renew/delete Lua scripts.
- Default TTL 30 seconds, timeout 3 seconds; caller should renew well before expiry (e.g. 10 seconds).
- Rejected means definitive negative reply or local invalid state; Unavailable means uncertain outcome. Stop protected work on either renewal failure. Cancellation after dispatch may leave a key until TTL. Never reuse a lost lease object.
- Local validity is conservative and not proof of distributed ownership; Redis failover, clock changes and pauses can invalidate assumptions. Durable character writes must use MySQL fencing in WS05. No production multi-gateway enablement yet.
- Release may be retried with the same owner token for cleanup; it cannot delete a different owner's key. A late command may leave an orphan until TTL; do not treat timeout as proof of non-execution.
- Run existing Core.Tests integration suite with CORE_TEST_REDIS_HOST and optional CORE_TEST_REDIS_PORT. New test covers concurrent acquisition, renewal, stale release and reacquisition. Use a dedicated test Redis.
- Build and live Redis tests not executed in authoring environment (SDK and Redis unavailable).
