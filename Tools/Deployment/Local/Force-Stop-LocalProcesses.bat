@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
echo [WARNING] Emergency force stop only. Use Stop-LocalStack.bat for normal shutdown.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\GameTool\Scripts\Server\Process\Stop-LocalGameProcesses.ps1" -Mode All
exit /b %ERRORLEVEL%
