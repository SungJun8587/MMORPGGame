# CFG31 HF1-A — split store verification

Run from repository root:

```powershell
.\GameTool\Scripts\Server\Database\Verify-AccountGameDb.bat
.\GameTool\Scripts\Server\Database\Verify-AccountGameDb.bat -Check
```

Default: in-memory service regression (central authentication, group isolation, duplicate names, foreign ownership and concurrent character limit). `-Check` additionally calls the existing DatabaseMigrator `validate` bridge; build DatabaseMigrator and set database password environment variables first. No SQL writes, fixtures or migrations are performed by this wrapper. This is not a live MySQL character creation/save, ticket or concurrency test. No changes to SQL or server runtime. Original CFG25 patch unavailable; this is a partial reconstruction, not an exact restore.
