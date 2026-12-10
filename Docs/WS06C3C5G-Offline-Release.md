# WS06C3C5G — Offline exposed account release prototype

No startup or production caller is added. External fencing assertion is not proof. Stop and isolate old Gateway/Zone writers, drain outstanding requests, verify authoritative Redis and writer coverage before any future integration. Do not enable experimental settings.

The shared preflight locks producer, recovery and exact SQL owner; validates strict history, exact Redis reservation and lease; rechecks history before exact owner deletion and phase-1 update in one SQL transaction. No Redis deletion. Existing released-account replay is intended to complete phase 1 later. A repeat after commit returns false, not idempotent success; ambiguous commits require inspection. Redis and SQL are not atomic together. Writer coverage remains a declaration. No positive release test yet; added negative tests only. SDK/Docker unavailable; build and integration tests not run.
