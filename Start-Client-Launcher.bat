@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0.") do set "BASE=%%~fI"

rem Source checkout: prefer the Release launcher.
set "CLIENT_DIR=%BASE%\GameViewer\Bin\Release"
if exist "%CLIENT_DIR%\GameViewer.Launcher.exe" goto run

rem Published package: launcher and this BAT are siblings.
set "CLIENT_DIR=%BASE%"
if exist "%CLIENT_DIR%\GameViewer.Launcher.exe" goto run

echo [ERROR] GameViewer.Launcher.exe not found.
echo [INFO] Build the launcher in Release or use the complete published package.
pause
exit /b 1

:run
start "GameViewer Launcher" /D "%CLIENT_DIR%" "%CLIENT_DIR%\GameViewer.Launcher.exe"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
    echo [ERROR] Launcher start failed: %RC%
    pause
)
exit /b %RC%
