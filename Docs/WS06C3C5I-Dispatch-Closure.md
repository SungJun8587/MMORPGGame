# WS06C-3C-5I — Dispatch closure optimization

The single admission coordinator tracks confirmed arming across legacy, durable and unified branches. After successful arming, mark the local flag before any external operation. Finally skips closure only for confirmed arming. Exceptions or false results during arming retain the previous conditional closure path: SQL permits only state 0 to transition to 2, so an ambiguous commit cannot close state 1. No recovery policy or schema changes. No startup replay activation; external process fencing remains an unresolved prerequisite.

Validation on target: build GatewayServer, run RecoveryIntegrationTests, exercise all three admission branches. Check successful arm produces no closure query, pre-arm failure closes state 0, post-arm failure retains state 1, and ambiguous arm commit cannot close state 1. Existing registry tests assert armed cannot close and closed cannot arm. These tests were not executed here.
