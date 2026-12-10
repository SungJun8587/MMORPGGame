# Project layout (WS06C3C5K)

- GameServer/: server projects, Config, GameData, GameTest, Game.sln
- GameViewer/: client projects, assets, GameViewer.sln
- Library/: shared libraries
- Tools/: PowerShell and Python tools
- Docs/: documentation (historical paths may differ)
- Root: all batch launchers. Server launchers set working directory to GameServer; viewer launchers pass the shared GameData path.

Build: `dotnet build GameServer/Game.sln -c Release` and `dotnet build GameViewer/GameViewer.sln -c Release`.
Recovery tests: `powershell -ExecutionPolicy Bypass -File GameServer/GameTest/RecoveryIntegrationTests/Run-RecoveryTests.ps1`.
XlsxConverter.bat generates local C# outputs only by default; external C++ output can be requested explicitly with --cpp-gen-out.
