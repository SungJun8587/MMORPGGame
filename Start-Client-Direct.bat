@echo off
setlocal
cd /d "%~dp0" || exit /b 1
if not exist "GameViewer\Bin\Release\GameViewer.App.exe" (
 echo [ERROR] Build the client first.
 pause
 exit /b 1
)
echo [INFO] Direct mode requires a separate development server allowing unauthenticated access.
start "GameViewer Direct" /D "%CD%\GameViewer\Bin\Release" "%CD%\GameViewer\Bin\Release\GameViewer.App.exe" --config "%~dp0GameViewer\GameViewer.Direct.json"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
