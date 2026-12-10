# WS06C-3C-3D-12 — uncertain entry timeout

Serialize timeout with confirmation using ZoneLock. Exact promoted binding and route required. On timeout/cancellation, complete pending result false, detach using existing final-save fence and send ZoneError to current client. Late ACK cannot confirm a completed attempt. No forced durable release.

Limitations: never-activated entries may remain fenced after detach; explicit classification and cancellation recovery are still required. Initial send exceptions, disconnected/replaced links, partial promotion and restart recovery are not solved. Experimental startup guard must remain enabled. No compilation or integration test performed.
