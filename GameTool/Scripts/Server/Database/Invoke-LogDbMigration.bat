@echo off
setlocal DisableDelayedExpansion
set "SCRIPT=%~dp0Invoke-LogDbMigration.ps1"
if not exist "%SCRIPT%" exit /b 1
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
exit /b %ERRORLEVEL%
