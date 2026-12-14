@echo off
setlocal
python "%~dp0Audit-UnusedLandscape.py" --restore %*
exit /b %errorlevel%
