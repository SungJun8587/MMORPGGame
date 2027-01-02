@echo off
setlocal
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\GameTool\Scripts\Server\Diagnostics\Check-TopologyReadiness.ps1" %*
exit /b %ERRORLEVEL%
