@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-GS01DC.ps1" %*
exit /b %ERRORLEVEL%
