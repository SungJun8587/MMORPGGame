@echo off
setlocal
where py >nul 2>&1
if errorlevel 1 goto fallback
py -3 "%~dp0Audit-GS04A.py" %*
exit /b %errorlevel%
:fallback
python "%~dp0Audit-GS04A.py" %*
exit /b %errorlevel%
