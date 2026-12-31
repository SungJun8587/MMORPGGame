# DBM01 — DatabaseMigrator

Independent .NET 8 CLI. Existing modes and arguments are unchanged. DBM02 relocates SQL and manifest into Schema and Config. The wrapper passes --server-root explicitly to preserve the GameServer/Runtime/TopologyStack supervisor lock. Migration 045 remains isolated in Schema/ManagedGame and is not embedded in the legacy server migration assembly.

## Build and verification

From repository root:

```powershell
dotnet build .\DatabaseMigrator\DatabaseMigrator.sln -c Release
```

Build GameServer and GameTool in Release as well. Use Get-DatabaseStatus.bat, Get-DatabaseHistory.bat and Validate-Database.bat in GameTool/Scripts/Server/Database. These are operational checks, not replacements for automated regression tests. No database reinitialization is needed for the relocation.

47 physical SQL files are retained (2 Account, 44 Game, 1 ManagedGame); the manifest selects 1 Account and 45 Game migrations. SQL bytes and history are unchanged. Operations SQL remains in GameServer/Persistence/Operations. GatewayServer packaging reads DatabaseMigrator/Schema/Game and preserves its package-relative Persistence/Schema destination. The server-root guard remains mandatory for writes; stop remote writers too.

## DBM03
Use `help` or `--version` without configuration. Commands accept the existing explicit `--config` and `--migration-root` paths. `status` and `history` use application credentials and validate the managed marker and exact history prefix; they fail on missing or inconsistent history. They do not perform full schema validation. All configured stores are included. No new SQL or DB changes. Existing write locks remain mandatory; remote writers must be stopped by the operator.

## DBM04 GameTool integration
Build explicitly with GameTool/Scripts/Server/Database/Build-DatabaseMigrator.bat. All database wrappers and topology preflight use the Release executable, not dotnet run. GameTool diagnostics remains read-only and exposes plan, validate, status and history. Rebuild after source changes.

## DBM05 backup and restore
Use existing --config, --migration-root, --server-root arguments. Install trusted MySQL 8 mysql and mysqldump clients on PATH.
- backup --apply --offline [--store GameDB01] [--backup-root <dir>]: offline logical dump, default Backups under migration root.
- backup-history [--backup-root <dir>]: list and hash-check manifests.
- verify-backup --backup-dir <dir>: verify length and SHA256.
- restore --store <reference> --backup-dir <dir> --apply --offline: only an existing empty database matching manifest identity. Validate afterward. Never import untrusted SQL or manifests.
- migrate: all pending databases are backed up before any migration writes. Failure blocks migration.
Stop all writers including remote writers. Backups contain sensitive data; use a restricted, encrypted backup directory outside source control, and copy to independent storage. MYSQL_PWD is passed only to child process but may be visible to privileged local processes. TLS is required, not certificate identity verification. SHA256 detects corruption, not malicious tampering. Restore is not atomic; partial imports require manual review. No automatic deletion, retention, rollback or account/grant restore. MySQL client stderr is suppressed to avoid leaking sensitive data.
