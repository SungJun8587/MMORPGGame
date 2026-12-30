@echo off
setlocal
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0GameTool\Scripts\Server\Process\Start-TopologyStack.ps1" -Mode Run %*
exit /b %ERRORLEVEL%
