@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Get-DockerPublishStatus.ps1" %*
exit /b %ERRORLEVEL%
