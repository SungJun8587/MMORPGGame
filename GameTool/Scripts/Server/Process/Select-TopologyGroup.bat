@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Select-TopologyGroup.ps1" %*
exit /b %ERRORLEVEL%
