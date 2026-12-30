@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
call "%~dp0Stop-TopologyStack.bat" -WaitForExit
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" exit /b %RC%
call "%~dp0Start-TopologyStack.bat" %*
exit /b %ERRORLEVEL%
