@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
call "%~dp0Build-GameTool.bat" Release
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" exit /b %RC%
call "%~dp0Start-GameTool.bat"
exit /b %ERRORLEVEL%
