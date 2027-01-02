@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Manage-DockerStack.ps1" -Mode Restart %*
exit /b %ERRORLEVEL%
