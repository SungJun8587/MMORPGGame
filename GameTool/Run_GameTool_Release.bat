@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
if not exist "Bin\Release\GameTool.exe" (echo Run Build_GameTool_Release.bat first. & exit /b 1)
"Bin\Release\GameTool.exe"
exit /b %errorlevel%
