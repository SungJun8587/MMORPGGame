@echo off
setlocal DisableDelayedExpansion
set "SCRIPT=%~dp0Invoke-DatabaseManager.ps1"
if not exist "%SCRIPT%" exit /b 1
powershell.exe -NoLogo -NoProfile -NoExit -ExecutionPolicy Bypass -File "%SCRIPT%" -Mode Session %*
exit /b %ERRORLEVEL%
