@echo off
setlocal
cd /d "%~dp0"
set "PROJECT=%~dp0GameServer\GameTool\GameTool.csproj"
set "EXE=%~dp0GameServer\Bin\Release\GameTool.exe"
if not exist "%PROJECT%" (
    echo [ERROR] GameTool project not found.
    pause
    exit /b 1
)
echo [1/2] Building GameTool Release...
dotnet build "%PROJECT%" -c Release --nologo
if errorlevel 1 (
    echo [ERROR] GameTool build failed.
    pause
    exit /b 1
)
if not exist "%EXE%" (
    echo [ERROR] GameTool.exe not found.
    pause
    exit /b 1
)
echo [2/2] Starting GameTool...
start "" /D "%~dp0GameServer\Bin\Release" "%EXE%"
exit /b 0
