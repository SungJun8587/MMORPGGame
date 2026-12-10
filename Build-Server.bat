@echo off
setlocal
cd /d "%~dp0" || exit /b 1
dotnet build "GameServer\Game.sln" -c Release %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
