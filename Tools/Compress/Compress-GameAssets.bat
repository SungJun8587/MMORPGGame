@echo off
setlocal DisableDelayedExpansion
set "TARGET=GameViewer\Assets"
if not "%~1"=="" (
    for %%I in ("%~1") do set "ROOT=%%~fI"
    goto check
)
for %%I in ("%~dp0.") do set "ROOT=%%~fI"
:findroot
if exist "%ROOT%\GameViewer\." if exist "%ROOT%\GameServer\." if exist "%ROOT%\Library\." goto check
for %%I in ("%ROOT%\..") do set "PARENT=%%~fI"
if /i "%PARENT%"=="%ROOT%" (
    echo [ERROR] MMORPGGame root not found.
    pause
    exit /b 1
)
set "ROOT=%PARENT%"
goto findroot
:check
if not exist "%ROOT%\%TARGET%\." (
    echo [ERROR] Source directory not found: "%ROOT%\%TARGET%"
    pause
    exit /b 1
)
if not exist "%~dp0Compress-Source.ps1" (
    echo [ERROR] Compress-Source.ps1 not found.
    pause
    exit /b 1
)
echo [INFO] Source: "%ROOT%\%TARGET%"
set "STAMP="
for /f %%T in ('powershell.exe -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmmss"') do set "STAMP=%%T"
if not defined STAMP (
    echo [ERROR] Cannot generate timestamp.
    pause
    exit /b 1
)
set "COMPRESS_SCRIPT=%~dp0Compress-Source.ps1"
set "COMPRESS_INPUT=%ROOT%\%TARGET%"
set "COMPRESS_OUTPUT=%~dp0GameAssets(%STAMP%).zip"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& $env:COMPRESS_SCRIPT -SourcePath $env:COMPRESS_INPUT -OutputPath $env:COMPRESS_OUTPUT -ExcludeFolders @()"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
    echo [ERROR] Compression failed.
) else (
    echo [OK] Compression completed.
)
pause
exit /b %RC%
