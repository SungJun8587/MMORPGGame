# WS06C-3C-3D-20

Bound detached discovery to 128 enumerated entries per maintenance tick using a resumable ConcurrentDictionary enumerator. Enumeration is weakly consistent; subsequent passes revisit entries. This bounds visited entries, not wall-clock time. Preserve exact binding and durable proof checks.

Add 30-second observational counters for started, requeued and retired workers, plus outstanding registry counts. Retired is not a durable-success counter. Early tracked includes healthy staged entries. Stop checks before dequeuing; already admitted work may finish. Existing shutdown drain now also waits for running recovery workers within the existing deadline; queued work is not drained or persisted. No forced ownership release. Experimental flags remain disabled.

Validation checklist (not executed): build Gateway; exercise >128 detached entries across ticks; concurrent registry replacement; retry and retirement counters; shutdown with active and queued workers; DB/Redis outage; verify no ownership release without proof. No .NET SDK available in authoring environment.
