# DS06C2
Run the existing four-argument updater with `--apply` appended. Only use a dedicated writable published client installation containing GameData and Assets, never the source tree. Close all viewers first. The new viewer holds a cooperative lock for its lifetime. Old viewers and external writers do not honor it.

Recovery: `dotnet run --project GameViewer/Updater -- recover C:/Deploy/GameViewer`

The updater verifies the signed stage, copies it onto the installation volume, verifies again, then renames the two trees while holding the exclusive lock. A pending transaction blocks the new viewer. On failure or process termination before commit, recover restores the old trees; after commit it cleans up. Stage is retained. No executable or config replacement. No automatic launch.

This is process-crash recovery, not a guarantee of power-loss durability: directory metadata flush is not implemented. No historical rollback after successful cleanup, anti-downgrade, disk-space preflight or protection against hostile local writers. Use a separate backup before testing. .NET/Windows runtime tests required.
