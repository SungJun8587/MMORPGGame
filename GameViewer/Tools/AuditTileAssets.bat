@echo off
python "%~dp0Audit-TileAssets.py" %*
exit /b %errorlevel%
