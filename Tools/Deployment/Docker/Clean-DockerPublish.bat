@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Clean-DockerPublish.ps1" %*
exit /b %ERRORLEVEL%
