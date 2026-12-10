# WS06C3C3D9 — staged unified dispatch

Adds exact owned binding lookup, asynchronous entry confirmation and identical packet retry (2s + 3s). Caller must already own the route, slot and early reservation. No live caller is added. Timeout preserves barriers; it does not prove non-activation. Existing startup guard remains. Activated-but-unconfirmed recovery, route allocation and disconnect/leave integration are required before wiring the coordinator. No schema or configuration changes. Compilation and runtime tests not performed.
