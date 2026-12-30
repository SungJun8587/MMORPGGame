@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
set "SCRIPT=%~dp0Set-DatabasePasswords.ps1"
if not exist "%SCRIPT%" (
    echo [ERROR] PowerShell script not found: "%SCRIPT%"
    exit /b 1
)
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -NoExit -File "%SCRIPT%" %*
exit /b %ERRORLEVEL%
