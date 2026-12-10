@echo off
setlocal
cd /d "%~dp0" || exit /b 1
call "%~dp0Stop-Server.bat"
if errorlevel 1 exit /b 1
call "%~dp0Start-Server.bat"
exit /b %ERRORLEVEL%
