@echo off
setlocal DisableDelayedExpansion
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0GameTool\Scripts\Client\Process\Start-GameViewer.ps1" -Mode Direct -RepositoryRoot "%~dp0."
exit /b %ERRORLEVEL%
