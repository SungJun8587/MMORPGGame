# DS06C2A

Run `dotnet run --project GameViewer/Updater.Tests -c Release`. Seven isolated temporary installations test normal commit and process exit at six transaction boundaries, followed by two recovery calls. No production files are used.

Markers are flushed to a temporary file then renamed. Invalid committed markers fail closed. Space checks are advisory, with a 64 MiB reserve, before staging and before copying to the installation volume. They cannot guarantee quotas or concurrent free space. No power-loss durability guarantee, persistent release history, downgrade protection or manual rollback is provided. Existing cooperative locking is unchanged. Tests require .NET 8; not executed in the authoring environment.
