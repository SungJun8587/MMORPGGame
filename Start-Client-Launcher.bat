@echo off
setlocal
set "CLIENT_DIR=K:\GitHub\MMORPGGame\GameViewer\Bin\Release"
if not exist "%CLIENT_DIR%\GameViewer.Launcher.exe" (
 echo [ERROR] Build the launcher first.
 pause
 exit /b 1
)
cd /d "%CLIENT_DIR%" || exit /b 1
start "GameViewer Launcher" /D "%CLIENT_DIR%" "%CLIENT_DIR%\GameViewer.Launcher.exe"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
 echo [ERROR] Operation failed: %RC%
 pause
)
exit /b %RC%
