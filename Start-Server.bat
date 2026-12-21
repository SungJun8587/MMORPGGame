@echo off
setlocal
cd /d "%~dp0" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "GameTool\Scripts\Server\Process\Start-AccountStack.ps1" -Zones 1 -Configuration Release -TrustDevelopmentCertificate
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
