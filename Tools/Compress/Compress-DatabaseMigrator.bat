@echo off
setlocal DisableDelayedExpansion
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Compress-DatabaseMigrator.ps1" %*
exit /b %ERRORLEVEL%
