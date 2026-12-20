@echo off
setlocal EnableExtensions
cd /d "%~dp0" || exit /b 1
set "PROJECT=%~dp0GameTool\GameTool.csproj"
set "SCRIPT=%~dp0GameTool\Scripts\Build\Test-GameToolBuild.ps1"
set "EXE=%~dp0GameTool\Bin\Release\GameTool.exe"
if not exist "%PROJECT%" (
 echo [ERROR] GameTool project not found: "%PROJECT%"
 pause
 exit /b 1
)
if not exist "%SCRIPT%" (
 echo [ERROR] GT50 build script not found: "%SCRIPT%"
 echo Apply the latest GameTool source and GT50 patches first.
 pause
 exit /b 1
)
echo [1/2] Validating and building GameTool Release...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -ProjectRoot "%~dp0GameTool" -Configuration Release
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] GameTool validation/build failed: %RC%
 echo [INFO] Build log: "%~dp0GameTool\BuildLogs\Test-GameToolBuild.log"
 pause
 exit /b %RC%
)
if not exist "%EXE%" (
 echo [ERROR] GameTool.exe not found: "%EXE%"
 pause
 exit /b 1
)
echo [2/2] Starting GameTool...
start "" /D "%~dp0GameTool\Bin\Release" "%EXE%"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Could not launch GameTool: %RC%
 pause
)
exit /b %RC%
