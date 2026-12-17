@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
where dotnet >nul 2>&1 || (echo .NET 8 SDK required. & exit /b 1)
if not exist "..\GameServer\GameCommon\ZoneCore\Game.ZoneCore.csproj" (echo Missing ZoneCore project. & exit /b 1)
if not exist "..\GameViewer\MapCore\Game.MapCore.csproj" (echo Missing MapCore project. & exit /b 1)
dotnet build "GameTool.csproj" -c Release
if errorlevel 1 exit /b 1
if not exist "Bin\Release\GameTool.exe" (echo Release executable missing. & exit /b 1)
exit /b 0
