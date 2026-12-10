@echo off
setlocal
cd /d "%~dp0" || exit /b 1
call "%~dp0Build-Client.bat" %*
if errorlevel 1 exit /b 1
start "MMORPG Server" cmd.exe /d /k call "%~dp0Start-Server.bat"
if errorlevel 1 exit /b 1
echo Wait for Processes launched and confirm Zone1 is ready.
choice /C YN /M "Start client now"
if errorlevel 2 exit /b 1
call "%~dp0Start-Client.bat"
exit /b %ERRORLEVEL%
