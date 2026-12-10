@echo off
setlocal
cd /d "%~dp0" || exit /b 1
if not exist "GameViewer\Bin\Release\GameViewer.App.exe" (
 echo [ERROR] Build the client first.
 pause
 exit /b 1
)
start "GameViewer" /D "%CD%\GameViewer\Bin\Release" "%CD%\GameViewer\Bin\Release\GameViewer.App.exe" --account
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
