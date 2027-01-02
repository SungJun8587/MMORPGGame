@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
call "%~dp0Stop-LocalStack.bat"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" exit /b %RC%
call "%~dp0Start-LocalStack.bat" %*
exit /b %ERRORLEVEL%
