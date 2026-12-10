# WS02A — Redis startup guard (transition)
Apply WS01 and WS02 first. This patch adds an opt-in Redis guard before persistence opens; the original production MySQL guard remains mandatory. It does not enable production multi-gateway. Existing feature settings remain unchanged.

Merge this section into GatewayServer.Features.json beside the executable (do not replace other sections):

```json
"StartupGuard": {
  "RedisEnabled": true,
  "WorldId": 1,
  "GatewayId": 1001,
  "Host": "127.0.0.1",
  "Port": 6379,
  "DbIndex": 0,
  "UserId": "",
  "Password": ""
}
```

Use the same Redis primary, DB and IDs for duplicate processes. Use private network and ACL; protect config secrets. Existing Redis transport has no TLS configuration in RedisNode. Default disabled. No automatic fallback on Redis failure. Renewal every 5s, TTL 30s, request timeout 3s. On renewal failure process terminates via FailFast; this intentionally prioritizes safety over graceful saving and requires journal/manual recovery. Normal shutdown releases Redis after persistence closes; MySQL claim is never automatically cleared. Redis alone is not a durable fence, including after failover or process suspension. Do not enable live multi-gateway until durable fencing and journal recovery are validated.

Manual tests (not executed): build Gateway project; start with disabled flag; start enabled against unavailable Redis (must reject); start two dev instances with same IDs and distinct ports (second rejected); different IDs (Redis allows, other existing guards still apply); stop normally and verify lease removal; kill Redis during running test and verify process exits; verify MySQL production claim remains after shutdown and crash. Test only with disposable data. No SDK or Redis executable available in patch environment.
