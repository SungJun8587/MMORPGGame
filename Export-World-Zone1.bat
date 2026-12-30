@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0.") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
set "EXE=%ROOT%\GameTool\Bin\Release\GameTool.exe"
if not exist "%EXE%" (
    echo [ERROR] Run Build-GameTool.bat first.
    exit /b 1
)
if not "%~1"=="" (
    set "MAP=%~f1"
    goto checkmap
)
set "OLD=%ROOT%\GameData\Maps\zone1.map.json"
set "NEW=%ROOT%\GameViewer\Assets\Maps\zone1.map.json"
if exist "%OLD%" if exist "%NEW%" (
    echo [ERROR] Two map files found. Provide the desired full map path as argument.
    exit /b 1
)
set "MAP=%OLD%"
if exist "%NEW%" set "MAP=%NEW%"
:checkmap
if not exist "%MAP%" (
    echo [ERROR] Map file missing: "%MAP%"
    exit /b 1
)
"%EXE%" --export-worldmap "%MAP%" "%ROOT%\GameData" "%ROOT%\zone1.png" 4096 63
exit /b %ERRORLEVEL%
