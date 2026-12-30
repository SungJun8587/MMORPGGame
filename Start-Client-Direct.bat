@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0.") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
if exist "%ROOT%\GameServer\Runtime\TopologyStack\active.json" (
    echo [ERROR] Direct mode is not valid against the managed topology. Use a separate development server.
    exit /b 1
)
set "EXE=%ROOT%\GameViewer\Bin\Release\GameViewer.App.exe"
set "CONFIG=%ROOT%\GameViewer\Config\GameViewer.Direct.json"
if not exist "%CONFIG%" set "CONFIG=%ROOT%\GameViewer\GameViewer.Direct.json"
if not exist "%EXE%" (
    echo [ERROR] Build the client first.
    exit /b 1
)
if not exist "%CONFIG%" (
    echo [ERROR] Direct configuration not found.
    exit /b 1
)
echo [INFO] Direct mode requires a separate unauthenticated development server.
start "GameViewer Direct" /D "%ROOT%\GameViewer\Bin\Release" "%EXE%" --config "%CONFIG%"
exit /b %ERRORLEVEL%
