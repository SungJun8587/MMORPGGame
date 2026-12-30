@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
call "%~dp0Build-Client.bat" %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" exit /b %RC%
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0GameTool\Scripts\Server\Process\Start-LocalTopology.ps1"
exit /b %ERRORLEVEL%
