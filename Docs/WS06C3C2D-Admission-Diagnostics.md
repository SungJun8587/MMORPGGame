# WS06C-3C-2D

Gateway-local observational diagnostics every 30 seconds, only when distributed admission is enabled. Suspect means a leave outstanding for 120 seconds or a stale Zone connection; not proof of orphanhood. No automatic deletion. Age uses monotonic time. Counters count attempts/results, not unique reservations; retries include recovery-only attempts. Snapshot is approximate under concurrency. Only tracked bindings are visible; Redis-only reservations and pre-exposure failures are not detected. Full scan O(n) every 30 seconds. Keep feature disabled pending build and integration tests.

Manual tests: normal active reservation must not be suspected merely due to age; leave pending for 120 seconds must be suspected; disconnected Zone must be reported; successful release must remove tracked entry; repeated failures increment counters without deleting reservations.
