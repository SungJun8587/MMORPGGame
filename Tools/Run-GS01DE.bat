@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-GS01DE.ps1" %*
exit /b %ERRORLEVEL%
