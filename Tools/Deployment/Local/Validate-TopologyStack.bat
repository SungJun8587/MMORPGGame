@echo off
setlocal
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%ROOT%\GameTool\Scripts\Server\Process\Start-TopologyStack.ps1" -Mode Validate %*
exit /b %ERRORLEVEL%
