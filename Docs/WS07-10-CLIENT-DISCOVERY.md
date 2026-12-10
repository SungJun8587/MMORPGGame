# WS07~10 client discovery readiness

Apply after WS07_08_Reconnect and WS07_10_Public_Discovery. Optional GameViewer.json fields:

```json
"GatewayDiscoveryOrigin": "https://localhost:7443",
"GatewayDiscoveryWorld": "world1"
```

Use the actual configured World ID. Enable AccountServer World.PublicDiscoveryEnabled only after testing. Empty origin preserves existing behavior. Account mode reconnect after prior entry checks the HTTPS endpoint on the existing connection worker, with five-second HTTP deadline, no redirects, no cookies, 4096-byte response limit. No credentials are sent to discovery. Response must match configured host/port, world and verified data version. Failure follows existing bounded reconnect policy; no direct-connect fallback. This is readiness verification, not endpoint migration. Existing game transport is not upgraded to TLS. Do not use this as authorization for multi-Gateway operation.

Validation required: build Core and App, run RouteRegression, exercise 200, 409, 503, timeout, mismatched host, disabled discovery and manual reconnect. SDK unavailable in patch environment; no runtime validation claimed.
