# DS06C2B — Release sequence

Resolve any DS06C2A pending transaction with the old updater before upgrading. Schema 2 requires a signed positive Int64 releaseSequence. Build with PatchRelease.py --sequence 1 (then 2, etc.). Publisher must allocate unique increasing numbers externally; no central allocator. Rebuild old schema-1 releases. Python downloader accepts schema 2 but only stages files.

C# --apply checks .patch-release under the installation lock before downloading and before applying. Same sequence and ID permits repair; lower sequence or different ID at same sequence fails. Committed recovery persists the sequence before removing the journal; uncommitted recovery does not advance it. Existing committed schema-1 transactions require old updater recovery. State is local, not signed or tamper-proof; deleting/restoring it or first installation bypasses historical protection. No manual rollback or permanent history yet. Do not run older updaters after migration. Process-crash design only, not power-loss guarantee.

Run dotnet run --project GameViewer/Updater.Tests -c Release. Tests cover existing checkpoints plus state and sequence checks.
