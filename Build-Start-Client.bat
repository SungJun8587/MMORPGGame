@echo off
setlocal
cd /d "%~dp0" || exit /b 1
call "%~dp0Build-Client.bat" %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" exit /b %RC%
call "%~dp0Start-Client.bat"
exit /b %ERRORLEVEL%
