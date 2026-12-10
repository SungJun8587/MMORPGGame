# WS06C-3C-4V
Run from project root with Docker Compose v2, PowerShell and .NET 8 SDK:
`powershell -ExecutionPolicy Bypass -File Game/GameTest/RecoveryIntegrationTests/Run-RecoveryTests.ps1`

Uses a unique Compose project, loopback ports 23306/26379, disposable MySQL and Redis containers. Do not use production credentials. Port collisions fail startup. Existing persistence tests migrate the empty database first; the new executable exercises the actual Gateway registry via friend assembly. The script then runs existing Redis tests. Cleanup removes only this Compose project's volumes. No server features are enabled. Synthetic ownership and receipt rows test SQL contracts, not actual packet/ACK or payload authenticity. Account tests use SQL-only tokens. Full Gateway/Zone process orchestration, Redis+SQL combined lease tests, crash injection, startup mode validation and exposed account replay remain outstanding. Tests have not been executed in the authoring environment.
