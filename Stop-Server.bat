@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
call "%~dp0Stop-TopologyStack.bat" -WaitForExit %*
exit /b %ERRORLEVEL%
