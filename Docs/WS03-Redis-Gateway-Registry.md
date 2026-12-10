# WS03 — Redis Gateway Registry

Apply after WS01, WS02 and WS02A. Deploy AccountServer first, then GatewayServer. Existing HTTPS authenticated presence API and Redis cluster-slot prefix are reused. No new dependencies or database migrations.

Set `World.AdvertisedClientHost` in GatewayServer.Features.json to a reachable client DNS name or IP. Existing World.Endpoint, World.Id and World.Key must be configured. ClientPort and MaxClients come from the actual Gateway options. Do not advertise a wildcard bind address. Without an advertised host the gateway remains visible in legacy presence but is not eligible for selection.

GET /internal/world/{id}/gateway-selection with X-World-Key returns the live non-full gateway with the fewest clients (load ratio then instance ID break ties). 503 means no eligible gateway or Redis failure. This is advisory only, not a reservation or a client redirect. Existing /worlds, /world-status and /gateways contracts remain unchanged. Existing 5s pulse, 15s logical expiry, 30s Redis key TTL remain unchanged. Registry metadata shares the existing Redis hash slot and is removed on unregister or expiry cleanup. Old gateways without metadata are excluded from selection. Deploy all AccountServer instances before enabling selection; mixed versions may leave stale metadata until expiry.

Production startup guard and loopback-only Zone discovery remain unchanged. No claim of cross-host gameplay support, lease-bound registry, or draining support yet. Presence is authenticated with the existing shared world key, not independently fenced per gateway. Normal stop unregisters before closing listeners, but stale selection is possible; client admission must remain authoritative.

Validation checklist (not executed here): build AccountServer and GatewayServer; configure Redis and two development gateways with distinct ports; check legacy world status; verify selection excludes full/unadvertised gateways; kill one gateway and check exclusion after 15 seconds from last pulse; verify normal unregister; stop Redis and expect 503; verify old gateway pulse compatibility. Never enable production multi-gateway until fencing and journal recovery are verified.
