@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0.") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\GameTool\Scripts\Server\Data\Clean-GeneratedData.ps1" %*
exit /b %ERRORLEVEL%
