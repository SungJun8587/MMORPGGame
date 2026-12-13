@echo off
setlocal
py -3 "%~dp0GenerateRoads.py" %*
if errorlevel 1 exit /b 1
