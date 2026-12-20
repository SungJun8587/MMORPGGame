@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Test-GS01DFPatch.ps1" %*
exit /b %ERRORLEVEL%
