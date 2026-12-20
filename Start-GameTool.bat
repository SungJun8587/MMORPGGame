@echo off
setlocal
cd /d "%~dp0" || exit /b 1
if not exist "GameTool\Bin\Release\GameTool.exe" (
 echo [ERROR] Build GameTool in Release configuration first.
 pause
 exit /b 1
)
start "GameTool" /D "%CD%\GameTool\Bin\Release" "%CD%\GameTool\Bin\Release\GameTool.exe"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
