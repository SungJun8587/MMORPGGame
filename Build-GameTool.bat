@echo off
setlocal EnableExtensions
cd /d "%~dp0" || exit /b 1
set "SCRIPT=%~dp0GameTool\Scripts\Tool\Tests\Test-GameToolBuild.ps1"
if not exist "%SCRIPT%" (
 echo [ERROR] GT50 build script not found: "%SCRIPT%"
 pause
 exit /b 1
)
set "CONFIG=Release"
if /I "%~1"=="Debug" set "CONFIG=Debug"
if /I "%~1"=="Release" set "CONFIG=Release"
echo [INFO] GameTool build configuration: %CONFIG%
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -ProjectRoot "%~dp0GameTool" -Configuration "%CONFIG%"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] GameTool build failed: %RC%
 echo [INFO] Build log: "%~dp0GameTool\BuildLogs\Test-GameToolBuild.log"
 pause
)
exit /b %RC%
