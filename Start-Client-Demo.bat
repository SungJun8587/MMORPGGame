@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0.") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
if not exist "%ROOT%\GameViewer\Bin\Release\GameViewer.App.exe" (
    echo [ERROR] Build the client first.
    exit /b 1
)
start "GameViewer Demo" /D "%ROOT%\GameViewer\Bin\Release" "%ROOT%\GameViewer\Bin\Release\GameViewer.App.exe" --demo
exit /b %ERRORLEVEL%
