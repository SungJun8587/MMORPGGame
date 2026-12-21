@echo off
setlocal
cd /d "%~dp0" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "GameTool\Scripts\Server\Process\Stop-LocalGameProcesses.ps1" -Mode Server
set "RC=%ERRORLEVEL%"
if "%RC%"=="2" exit /b 2
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
