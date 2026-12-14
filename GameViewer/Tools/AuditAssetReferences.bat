@echo off
setlocal
python "%~dp0Audit-AssetReferences.py" %*
exit /b %errorlevel%
