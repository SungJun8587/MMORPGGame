@echo off
setlocal
cd /d "%~dp0.."
py -3 Tools\Verify-GS04I.py --archive "%~1"
exit /b %errorlevel%
