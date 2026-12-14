@echo off
chcp 65001 >nul
setlocal DisableDelayedExpansion
set "ROOT=%~dp0"
set "EXE=%ROOT%GameTool\Bin\Release\GameTool.exe"
if not exist "%EXE%" (
    echo [ERROR] GameTool.exe not found. Run RunGameTool.bat to build first.
    exit /b 1
)
"%EXE%" --export-worldmap "%ROOT%GameData\Maps\zone1.map.json" "%ROOT%GameData" "%~dp0zone1.png" 4096 63
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" echo Export failed. Exit code: %RC%
exit /b %RC%
