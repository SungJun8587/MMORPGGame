@echo off
setlocal
cd /d "%~dp0.."
where py >nul 2>nul
if not errorlevel 1 (
  py -3 Tools\Run-GS04G.py %*
) else (
  python Tools\Run-GS04G.py %*
)
exit /b %errorlevel%
