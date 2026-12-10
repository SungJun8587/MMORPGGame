@echo off
setlocal
cd /d "%~dp0" || exit /b 1
call "%~dp0Build-Client.bat" %*
if errorlevel 1 exit /b 1
call "%~dp0Start-Client-Direct.bat"
exit /b %ERRORLEVEL%
