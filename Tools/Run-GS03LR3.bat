@echo off
setlocal
pushd "%~dp0.." || exit /b 1
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "Tools\Run-GS03LR3.ps1" %*
set "RC=%ERRORLEVEL%"
popd
exit /b %RC%
