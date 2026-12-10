# WS06C-3C-3D-5 — Final ACK staging

Send the extended ACK only after exact durable receipt and Redis release proof. Replay on matching final payload under the existing travel lock. Keep all Gateway admission, account and travel fences. ACK delivery is not Zone cleanup confirmation; a subsequent correlated completion handshake is required before retirement. No production activation. Proof registry remains unbounded pending retirement. Build and integration tests not run (SDK unavailable).
