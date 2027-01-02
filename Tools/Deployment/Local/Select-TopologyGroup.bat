@echo off
setlocal
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
set "TARGET=%ROOT%\GameTool\Scripts\Server\Process\Select-TopologyGroup.bat"
if not exist "%TARGET%" (
    echo [ERROR] Required script not found: "%TARGET%"
    exit /b 2
)
call "%TARGET%" %*
set "RC=%ERRORLEVEL%"
exit /b %RC%
