@echo off
setlocal
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0GameTool\Scripts\Server\Process\Start-TopologyStack.ps1" -Mode Validate %*
exit /b %ERRORLEVEL%
