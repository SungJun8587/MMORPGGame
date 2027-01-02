@echo off
setlocal
chcp 65001 >nul
set "SCRIPT=%~dp0Collect-Release.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -Project "GameViewer"
set "EXIT_CODE=%ERRORLEVEL%"
echo.
if not "%EXIT_CODE%"=="0" echo [FAILED] Check the error message above.
pause
exit /b %EXIT_CODE%
