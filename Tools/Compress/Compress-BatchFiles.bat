@echo off
setlocal DisableDelayedExpansion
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
if not exist "%ROOT%\GameServer\." (
    echo [ERROR] MMORPGGame root not found: "%ROOT%"
    pause
    exit /b 1
)
if not exist "%~dp0Compress-Source.ps1" (
    echo [ERROR] Compress-Source.ps1 not found.
    pause
    exit /b 1
)
echo [INFO] Source: "%ROOT%" - root .bat files only
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Compress-Source.ps1" -SourcePath "%ROOT%" -RootFilesOnly -IncludeExtensions ".bat" -ArchiveNamePrefix "MMORPGGame-BatchFiles"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
    echo [ERROR] Compression failed.
) else (
    echo [OK] Compression completed.
)
pause
exit /b %RC%
