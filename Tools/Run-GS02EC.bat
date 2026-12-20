@echo off
setlocal
if "%~2"=="" (
  echo Usage: Run-GS02EC.bat config.json new-report-directory
  exit /b 2
)
dotnet run --project "%~dp0..\GameServer\Tools\GatewayLoadTest\Game.GatewayLoadTest.csproj" -c Release -- --local-test "%~f1" "%~f2"
exit /b %errorlevel%
