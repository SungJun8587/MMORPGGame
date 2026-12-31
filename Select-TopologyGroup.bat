@echo off
setlocal
cd /d "%~dp0" || exit /b 1
set "TARGET=%~dp0GameTool\Scripts\Server\Process\Select-TopologyGroup.bat"
if not exist "%TARGET%" (
    echo [ERROR] Required script not found: "%TARGET%"
    exit /b 2
)
call "%TARGET%" %*
set "RC=%ERRORLEVEL%"
exit /b %RC%
