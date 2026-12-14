@echo off
setlocal
python "%~dp0Audit-UnusedLandscape.py" --quarantine %*
exit /b %errorlevel%
