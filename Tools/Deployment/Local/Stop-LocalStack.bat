@echo off
setlocal
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%ROOT%\GameTool\Scripts\Server\Process\Stop-TopologyStack.ps1" -WaitForExit %*
exit /b %ERRORLEVEL%
