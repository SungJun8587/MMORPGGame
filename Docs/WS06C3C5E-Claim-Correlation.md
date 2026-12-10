# WS06C-3C-5E — Claim correlation

Read-only preflight now checks the character component of a Redis claim tombstone against the SQL zone subject, in the same Lua observation. Canonical nonzero decimal session syntax and uint64 range are checked without numeric conversion. SQL does not persist the session ID, so exact session correlation is not established. Unclaimed cancellation remains allowed only with existing SQL proof. No account deletion or startup activation is introduced. External process fencing remains required.

Tests added: matching and mismatched character, stale generation, unclaimed cancellation. Run existing RecoveryIntegrationTests/Run-RecoveryTests.ps1. Compilation and integration execution not performed in this environment.
