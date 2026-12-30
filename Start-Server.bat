@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
call "%~dp0Start-TopologyStack.bat" %*
exit /b %ERRORLEVEL%
