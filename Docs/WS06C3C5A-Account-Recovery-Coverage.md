# WS06C-3C-5A — Account recovery coverage integration

Strict diagnostic coverage accepts CLOSED (2) only with no reservation, or ARMED (1) with an exact linked completed reservation and existing removal proof. NULL and NOT_ARMED fail closed. Character intents and attempts must cover each other; reverse reservation coverage remains mandatory. Legacy diagnostic behavior is unchanged. MySQL null-safe equality prevents UNKNOWN from bypassing NOT predicates.

No account release authorization is added. Historical writers may omit attempts; offline fencing, Redis verification and atomic release remain prerequisites. No schema changes. Run Game/GameTest/RecoveryIntegrationTests/Run-RecoveryTests.ps1 in a dedicated test environment. Added tests for closed-only character, NOT_ARMED, NULL and missing attempt. SDK and Docker unavailable here; tests not executed.
