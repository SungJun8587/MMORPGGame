@echo off
setlocal
cd /d "%~dp0" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "Tools\Build-GameViewer.ps1" -Configuration Release %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
