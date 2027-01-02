# Shared deployment helpers. Compatible with Windows PowerShell 5.1.
function New-PackageLauncher {
    param([string]$Directory, [string[]]$ExecutableNames)
    $selected = $null
    foreach ($name in $ExecutableNames) {
        if (Test-Path -LiteralPath (Join-Path $Directory $name) -PathType Leaf) { $selected = $name; break }
    }
    if (-not $selected) { throw "Expected executable missing ($($ExecutableNames -join ', '))" }
    return $selected
}
function Write-PackageRootLauncher {
    param([string]$OutputRoot, [string]$PackageName, [string]$ExecutableName, [string]$ConfigFile = "")
    $packageDir = Join-Path $OutputRoot $PackageName
    if (-not (Test-Path -LiteralPath (Join-Path $packageDir $ExecutableName) -PathType Leaf)) {
        throw "Cannot create launcher: executable missing from $packageDir"
    }
    $launcherPath = Join-Path $OutputRoot ($PackageName + '_Run.bat')
    $temporaryPath = $launcherPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    $dataCheckLines = @()
    if ($PackageName -eq 'ZoneServer') {
        $dataCheckLines = @(
            'if not exist "..\GameData\Hero.json" (echo [FAILED] Missing Packages\GameData\Hero.json & pause & exit /b 1)',
            'if not exist "..\GameData\Monster.json" (echo [FAILED] Missing Packages\GameData\Monster.json & pause & exit /b 1)'
        )
    }
    $configLines = @()
    if (-not [string]::IsNullOrWhiteSpace($ConfigFile)) {
        $configLines = @(
            ('if not exist "Config\' + $ConfigFile + '" (echo [FAILED] Missing Config\' + $ConfigFile + ' & pause & exit /b 1)'),
            ('set "CONFIG_ARG=--config=%CD%\Config\' + $ConfigFile + '"')
        )
    }
    $lines = @(
        '@echo off',
        'setlocal',
        ('cd /d "%~dp0' + $PackageName + '" || (echo [FAILED] Package folder missing. & pause & exit /b 1)'),
        ('"%CD%\' + $ExecutableName + '" %*'),
        'set "EXIT_CODE=%ERRORLEVEL%"',
        'if not "%EXIT_CODE%"=="0" (',
        '  echo.',
        '  echo [FAILED] Exit code: %EXIT_CODE%',
        '  pause',
        ')',
        'exit /b %EXIT_CODE%'
    )
    if ($PackageName -eq 'XlsxConverter') {
        $converterLines = @(
            'if not "%~1"=="" goto :custom_args',
            'set "DATA_DIR=%~dp0GameData"',
            'if not exist "%DATA_DIR%\*.xlsx" (',
            '  echo [FAILED] No Excel files found in GameData.',
            '  echo Place Excel files in Packages\GameData or specify input and --out.',
            '  pause',
            '  exit /b 2',
            ')',
            ('"%CD%\' + $ExecutableName + '" "%DATA_DIR%" --out "%DATA_DIR%"'),
            'goto :capture_exit',
            ':custom_args',
            ('"%CD%\' + $ExecutableName + '" %*'),
            ':capture_exit'
        )
        $lines = @($lines[0..2]) + $converterLines + @($lines[4..($lines.Count - 1)])
    }
    if ($dataCheckLines.Count -gt 0) {
        $lines = @($lines[0..2]) + $dataCheckLines + @($lines[3..($lines.Count - 1)])
    }
    if ($configLines.Count -gt 0) {
        $lines = @($lines[0..2]) + $configLines + @(('"%CD%\' + $ExecutableName + '" "%CONFIG_ARG%" %*')) + @($lines[4..($lines.Count - 1)])
    }
    try {
        [IO.File]::WriteAllLines($temporaryPath, $lines, [Text.Encoding]::ASCII)
        Move-Item -LiteralPath $temporaryPath -Destination $launcherPath -Force -ErrorAction Stop
    } finally {
        if (Test-Path -LiteralPath $temporaryPath) { Remove-Item -LiteralPath $temporaryPath -Force -ErrorAction SilentlyContinue }
    }
    # Clean up launchers created by the previous version of the collector.
    $legacyLauncher = Join-Path $packageDir 'Run.bat'
    if (Test-Path -LiteralPath $legacyLauncher) { Remove-Item -LiteralPath $legacyLauncher -Force }
    return $launcherPath
}
# Generate the package-only cleanup launcher alongside XlsxConverter_Run.bat.
function Write-XlsxConverterCleanLauncher {
    param([Parameter(Mandatory=$true)][string]$OutputRoot)
    $dataDir = Join-Path $OutputRoot 'GameData'
    if (-not (Test-Path -LiteralPath $dataDir -PathType Container)) {
        throw "Cannot create XlsxConverter clean launcher: GameData missing from $OutputRoot"
    }
    $launcherPath = Join-Path $OutputRoot 'XlsxConverter_Clean_Run.bat'
    $temporaryPath = $launcherPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    $body = @'
@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Package-only cleanup. Run separately from XlsxConverter_Run.bat.
set "DATA_DIR=%~dp0GameData"
set "LOG=%~dp0XlsxConverter_Clean_Run.log"
set "FAILED=0"
set "DELETED=0"

if not exist "%~dp0XlsxConverter_Run.bat" goto :MissingPackage
if not exist "%DATA_DIR%\" goto :MissingPackage
if not exist "%DATA_DIR%\*.xlsx" goto :MissingExcel
rem Refuse a linked GameData directory: never clean a junction to the source tree.
powershell.exe -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; try { $d=Get-Item -LiteralPath $env:DATA_DIR -Force; if (-not $d.PSIsContainer -or ($d.Attributes -band [IO.FileAttributes]::ReparsePoint)) { exit 1 }; exit 0 } catch { exit 1 }"
if errorlevel 1 goto :UnsafeData

echo.
echo Target: "%DATA_DIR%"
echo Clean generated JSON and .XlsxConverter.stamp only.
echo Keep Excel files, CombatPower.json, ZoneLink.json, Maps and all other folders.
echo Stop ZoneServer and XlsxConverter first. This is the shared package GameData.
echo Rebuild the generated JSON and required manifests before restarting servers.
echo.
echo Files to delete:
for /f "eol=| delims=" %%F in ('dir /b /a-d "%DATA_DIR%\*.json" 2^>nul') do (
    if /i "%%~xF"==".json" if /i not "%%F"=="CombatPower.json" if /i not "%%F"=="ZoneLink.json" echo   "%%F"
)
if exist "%DATA_DIR%\.XlsxConverter.stamp" if not exist "%DATA_DIR%\.XlsxConverter.stamp\" echo   ".XlsxConverter.stamp"
echo.
choice /c YN /m "Delete the listed generated files now"
if not "%ERRORLEVEL%"=="1" goto :Canceled

rem CHOICE returns 1 for Y. Reset its status before checking log creation.
call :InitializeLog
if not errorlevel 1 goto :LogReady
set "LOG=%TEMP%\XlsxConverter_Clean_Run_%RANDOM%_%RANDOM%.log"
call :InitializeLog
if errorlevel 1 goto :LogError
echo [WARNING] Package log unavailable. Using temporary log.
:LogReady
for /f "eol=| delims=" %%F in ('dir /b /a-d "%DATA_DIR%\*.json" 2^>nul') do (
    if /i "%%~xF"==".json" if /i not "%%F"=="CombatPower.json" if /i not "%%F"=="ZoneLink.json" (
        del /f /q /a "%DATA_DIR%\%%F" >nul 2>&1
        if exist "%DATA_DIR%\%%F" (
            echo [FAILED] "%%F"
            echo FAILED "%%F">> "%LOG%"
            set /a FAILED+=1 >nul
        ) else (
            echo Deleted: "%%F"
            echo Deleted "%%F">> "%LOG%"
            set /a DELETED+=1 >nul
        )
    )
)
if exist "%DATA_DIR%\.XlsxConverter.stamp" (
    if exist "%DATA_DIR%\.XlsxConverter.stamp\" (
        echo [FAILED] .XlsxConverter.stamp is a directory. Not removed.
        echo FAILED stamp is a directory>> "%LOG%"
        set /a FAILED+=1 >nul
    ) else (
        del /f /q /a "%DATA_DIR%\.XlsxConverter.stamp" >nul 2>&1
        if exist "%DATA_DIR%\.XlsxConverter.stamp" (
            echo [FAILED] .XlsxConverter.stamp
            echo FAILED .XlsxConverter.stamp>> "%LOG%"
            set /a FAILED+=1 >nul
        ) else (
            echo Deleted: .XlsxConverter.stamp
            echo Deleted .XlsxConverter.stamp>> "%LOG%"
            set /a DELETED+=1 >nul
        )
    )
)
echo.
echo Deleted %DELETED% file(s), failed %FAILED% file(s).
echo Deleted %DELETED% file(s), failed %FAILED% file(s).>> "%LOG%"
echo Log: "%LOG%"
if not "%FAILED%"=="0" (
    echo [FAILED] Close programs locking the files and try again.
    pause
    exit /b 1
)
echo [SUCCESS] Run XlsxConverter_Run.bat to regenerate the JSON data.
pause
exit /b 0

:Canceled
echo Canceled. No files deleted.
pause
exit /b 0

:MissingPackage
echo [FAILED] Run Collect-XlsxConverter.bat first. Package or GameData missing.
pause
exit /b 2

:MissingExcel
echo [FAILED] No Excel files in "%DATA_DIR%". Nothing deleted.
pause
exit /b 2

:UnsafeData
echo [FAILED] GameData is not a regular folder or could not be checked. Nothing deleted.
pause
exit /b 2

:LogError
echo [FAILED] Unable to write "%LOG%". Nothing deleted.
pause
exit /b 1

:InitializeLog
rem PowerShell returns an explicit status, independent of CHOICE or ECHO.
powershell.exe -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; try { [IO.File]::WriteAllLines($env:LOG, [string[]]@(('XlsxConverter cleanup ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')), ('Target: ' + $env:DATA_DIR))); exit 0 } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }"
exit /b %ERRORLEVEL%
'@
    try {
        [IO.File]::WriteAllLines($temporaryPath, ($body -split '\r?\n'), [Text.Encoding]::ASCII)
        Move-Item -LiteralPath $temporaryPath -Destination $launcherPath -Force -ErrorAction Stop
    } finally {
        if (Test-Path -LiteralPath $temporaryPath) { Remove-Item -LiteralPath $temporaryPath -Force -ErrorAction SilentlyContinue }
    }
    return $launcherPath
}

function Publish-PackageDirectory {
    param([string]$Stage, [string]$Destination)
    $parent = Split-Path -Parent $Destination
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    $backup = $Destination + '.previous-' + [guid]::NewGuid().ToString('N')
    $hadOld = Test-Path -LiteralPath $Destination
    if ($hadOld) { Move-Item -LiteralPath $Destination -Destination $backup -ErrorAction Stop }
    try {
        Move-Item -LiteralPath $Stage -Destination $Destination -ErrorAction Stop
    } catch {
        if ($hadOld -and (Test-Path -LiteralPath $backup)) { Move-Item -LiteralPath $backup -Destination $Destination -ErrorAction SilentlyContinue }
        throw
    }
    if ($hadOld) {
        try { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction Stop }
        catch { Write-Warning "Previous package remains at $backup. Remove it manually after checking the new package." }
    }
}
