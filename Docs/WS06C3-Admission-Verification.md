# WS06C-3A: committed reservation verification

Adds a read-only Lua operation to check active membership under the expected generation. Pending, unknown, released and stale-generation reservations are rejected. Transport errors remain Unavailable. No gameplay path is enabled by this patch.

The check is not atomic with BattleZone activation and does not bind account, character or session. Before enabling admission, implement authenticated reservation-bearing entry and removal messages, Zone-thread replay fencing, authoritative generation initialization and recovery, and release only after verified removal. Keep existing local capacity and production restrictions. Redis failover can invalidate observations; no automatic reset is safe.

Apply after WS06C-2. Run Core.Tests RedisZoneAdmissionTests with CORE_TEST_REDIS_HOST and optional CORE_TEST_REDIS_PORT against a disposable Redis instance. Test additions cover pending, committed, stale generation, unknown ID and released ID. No build or live Redis execution was performed in the patch environment.
