# WS06C-3C-2 — Admission failure recovery (partial)

Apply after WS06C3C1. Keep distributed admission disabled on both servers.

- Duplicate reservation enter is ignored, not answered with a competing failure.
- Negative enter response requests a fenced leave before clearing the route.
- Explicit leave requests are retried every five seconds by existing maintenance loop, only against original authenticated current Zone node. ACK success removes tracking. No timeout-based Redis release.
- Duplicate leave is safe under existing Zone tombstone logic; no claim means no positive ACK.

Remaining: entry timeout, lost Claim reply, unclaimed reservation retirement, durable recovery, retry backpressure and generation replacement. No compile or runtime validation in this environment.

Manual tests: duplicate enter while Claim pending and after activation; negative response then leave; drop first leave or ACK and observe retry; replace Zone connection and verify no retarget; disable admission and verify legacy path unchanged. Check Redis capacity and actual entities after each test.
