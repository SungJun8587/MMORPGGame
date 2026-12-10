# WS06C-3C-3C-3C-1

Fail-closed receive dispatch for unified OwnedEnter. Validates authenticated current link, exact wire format, generation, reservation and ownership identity. All unified requests remain rejected; no Redis claim, ACK, staging or activation. Legacy OwnedCancel is blocked in admission mode, matching existing restore/activate guards. Legacy non-admission behavior unchanged. No proof of MySQL ownership or cancellation is implied. Keep both experimental features disabled. Build and integration tests required.
