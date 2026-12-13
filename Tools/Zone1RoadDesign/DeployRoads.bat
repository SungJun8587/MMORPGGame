@echo off
py -3 "%~dp0DeployRoads.py" %*
exit /b %errorlevel%
