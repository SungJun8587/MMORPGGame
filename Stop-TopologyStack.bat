@echo off
setlocal
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0GameTool\Scripts\Server\Process\Stop-TopologyStack.ps1" %*
exit /b %ERRORLEVEL%
