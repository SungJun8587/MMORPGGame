@echo off
setlocal
if "%~4"=="" (
 echo Usage: AuditRoads.bat map.json Block.json Landscape.json output-directory
 exit /b 2
)
py -3 "%~dp0AuditRoads.py" --map "%~1" --block "%~2" --landscape "%~3" --output "%~4"
exit /b %errorlevel%
