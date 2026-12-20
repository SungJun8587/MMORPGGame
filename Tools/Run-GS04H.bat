@echo off
setlocal
cd /d "%~dp0.."
where py >nul 2>&1
if not errorlevel 1 (
  py -3 "%~dp0Run-GS04H.py" %*
) else (
  python "%~dp0Run-GS04H.py" %*
)
exit /b %errorlevel%
