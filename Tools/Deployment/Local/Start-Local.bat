@echo off
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
call "%ROOT%\Build-Client.bat" %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" exit /b %RC%
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\GameTool\Scripts\Server\Process\Start-LocalTopology.ps1"
exit /b %ERRORLEVEL%
