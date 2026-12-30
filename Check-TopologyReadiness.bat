@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0GameTool\Scripts\Server\Diagnostics\Check-TopologyReadiness.ps1" %*
exit /b %ERRORLEVEL%
