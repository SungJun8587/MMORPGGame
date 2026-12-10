# WS06C-3C-3C-3C-3I

Known Unified OwnedCancel retries can retire an unclaimed reservation only after exact MySQL Released/epoch/transfer/revision-zero observation and local cancellation. Redis release is atomic against claim. No MySQL mutation, ACK, claim dispatch or gameplay activation. Unknown reservations and ambiguous claims remain protected. Gateway must independently establish release; no end-to-end coordinator yet. Queue rejection can leave recovery in flight until restart. Keep experimental features disabled.

Validation required: exact release, wrong epoch/transfer/revision, active ownership, Redis claim winner, lost response retry, queue shutdown, reconnect. No SDK or integration execution in this environment.
