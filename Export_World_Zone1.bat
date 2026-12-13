@echo off
chcp 65001 >nul
setlocal DisableDelayedExpansion
"K:\GitHub\MMORPGGame\GameServer\Bin\Release\GameTool.exe" --export-worldmap "K:\GitHub\MMORPGGame\GameData\Maps\zone1.map.json" "K:\GitHub\MMORPGGame\GameData" "%~dp0zone1.png" 4096 63
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" echo Export failed. Exit code: %RC%
exit /b %RC%
