@echo off
python "%~dp0Audit-LegacyCatalogs.py" %*
exit /b %errorlevel%
