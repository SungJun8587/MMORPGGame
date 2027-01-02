@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Prepare-DockerStack.ps1" %*
exit /b %ERRORLEVEL%
