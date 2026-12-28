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
