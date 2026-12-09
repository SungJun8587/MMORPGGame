@echo off
setlocal
cd /d "%~dp0"
where dotnet >nul 2>&1
if errorlevel 1 (
    echo .NET SDK not found.
    pause
    exit /b 1
)
dotnet run --project "GameTool\GameTool.csproj" --configuration Release
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" pause
exit /b %RC%
