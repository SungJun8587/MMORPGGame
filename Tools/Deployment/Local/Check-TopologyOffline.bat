@echo off
setlocal
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
set "SCRIPT=%ROOT%\GameTool\Scripts\Server\Process\Check-TopologyOffline.ps1"
if not exist "%SCRIPT%" (
    echo [FAILED] Missing Check-TopologyOffline.ps1
    exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
exit /b %errorlevel%
