# WS06C-3C-3D-19

Apply after D18. Both recovery schedulers now use FIFO rotation with exact registry identity checks, a 128-item per-queue scan budget, and shared four-worker limit. Early failure publication is centralized using Interlocked.Exchange. Workers requeue only if their exact registry entry survives. Alternating first access is best effort, not strict fairness. Detached-entry discovery still scans the registry. No durable queue or shutdown drain is added. Existing proof checks and experimental feature flags are unchanged.

Validation required: build Gateway; test duplicate early failure publication, stale queue entries, backoff rotation, four-worker limit, simultaneous early/unified backlog, successful retirement, failed retirement and shutdown/restart. No .NET SDK available in authoring environment.
