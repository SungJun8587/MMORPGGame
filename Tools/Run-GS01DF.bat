@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-GS01DF.ps1" %*
exit /b %ERRORLEVEL%
