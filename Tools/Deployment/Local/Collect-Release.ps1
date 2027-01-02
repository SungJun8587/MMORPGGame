[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)]
    [ValidateSet('GameServer','GameViewer','GameTool')]
    [string]$Project,
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
try {
    $deploymentDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $repoRoot = [System.IO.Path]::GetFullPath((Join-Path $deploymentDir '..\..\..'))
    $source = Join-Path $repoRoot (Join-Path $Project 'Bin\Release')
    if (-not (Test-Path -LiteralPath $source -PathType Container)) {
        throw "Release directory not found: $source`nBuild the $Project project in Release mode first."
    }
    if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
        . (Join-Path $deploymentDir '../Deployment-Helpers.ps1')
        $OutputRoot = (Get-DeploymentPaths).Packages
    }
    $outputBase = [System.IO.Path]::GetFullPath($OutputRoot)
    . (Join-Path $deploymentDir 'Package-Helpers.ps1')
    $destination = Join-Path $outputBase $Project
    $stage = Join-Path $outputBase ('.staging-' + $Project + '-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage -Force | Out-Null

    # Keep the directory structure intact; omit only temporary/debug artifacts.
    $excludedExtensions = @('.pdb', '.ilk', '.exp', '.obj', '.tmp', '.log')
    $excludedDirectoryNames = @('obj', '.vs')
    $sourceFull = [System.IO.Path]::GetFullPath($source).TrimEnd('\','/')
    $files = @(Get-ChildItem -LiteralPath $source -Recurse -File -Force | Where-Object {
        $relative = $_.FullName.Substring($sourceFull.Length).TrimStart('\','/')
        $segments = $relative -split '[\\/]'
        # Exclude compiler-generated XML documentation only when a matching assembly exists.
        $isAssemblyDocumentation = $_.Extension -ieq '.xml' -and (
            (Test-Path -LiteralPath (Join-Path $_.DirectoryName ($_.BaseName + '.dll')) -PathType Leaf) -or
            (Test-Path -LiteralPath (Join-Path $_.DirectoryName ($_.BaseName + '.exe')) -PathType Leaf))
        (-not $isAssemblyDocumentation) -and
        ($excludedExtensions -notcontains $_.Extension.ToLowerInvariant()) -and
        (@($segments | Where-Object { $excludedDirectoryNames -contains $_ }).Count -eq 0)
    })
    if ($files.Count -eq 0) {
        Remove-Item -LiteralPath $stage -Force -Recurse
        throw "No distributable files found in: $source"
    }
    $copiedBytes = [long]0
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($sourceFull.Length).TrimStart('\','/')
        $target = Join-Path $stage $relative
        $targetParent = Split-Path -Parent $target
        if (-not (Test-Path -LiteralPath $targetParent)) {
            New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
        $copiedBytes += $file.Length
    }
    $exeNames = if ($Project -eq 'GameViewer') { @('GameViewer.App.exe','GameViewer.exe') } elseif ($Project -eq 'GameTool') { @('GameTool.exe') } else { @('GameServer.exe') }
    $launchFile = New-PackageLauncher -Directory $stage -ExecutableNames $exeNames
    $summary = @(
        "Project: $Project"
        "Source: $source"
        "Destination: $destination"
        "Files: $($files.Count)"
        "Bytes: $copiedBytes"
        "Created: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
        'Note: Review configuration files and credentials before distribution.'
    )
    $summary | Set-Content -LiteralPath (Join-Path $stage '_collection-info.txt') -Encoding UTF8
    Publish-PackageDirectory -Stage $stage -Destination $destination
    # Place the launcher beside the package directory, not inside it.
    $rootLauncher = Write-PackageRootLauncher -OutputRoot $outputBase -PackageName $Project -ExecutableName $launchFile
    if ($Project -eq 'GameViewer') {
        # Match Start-Client.bat: start from the packaged Release directory and pass --account.
        # Preserve the caller's console instead of blocking it on the GUI process.
        $viewerLines = @(
            '@echo off',
            'setlocal',
            'cd /d "%~dp0" || exit /b 1',
            ('if not exist "' + $Project + '\' + $launchFile + '" ('),
            ' echo [ERROR] GameViewer executable not found. Collect the Release package first.',
            ' pause',
            ' exit /b 1',
            ')',
            ('start "GameViewer" /D "%CD%\' + $Project + '" "%CD%\' + $Project + '\' + $launchFile + '" --account %*'),
            'set "RC=%ERRORLEVEL%"',
            'if not "%RC%"=="0" (',
            ' echo [ERROR] Operation failed: %RC%',
            ' pause',
            ')',
            'exit /b %RC%'
        )
        $tempLauncher = $rootLauncher + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
        try {
            [IO.File]::WriteAllLines($tempLauncher, $viewerLines, [Text.Encoding]::ASCII)
            Move-Item -LiteralPath $tempLauncher -Destination $rootLauncher -Force -ErrorAction Stop
        } finally {
            if (Test-Path -LiteralPath $tempLauncher) { Remove-Item -LiteralPath $tempLauncher -Force -ErrorAction SilentlyContinue }
        }
    }
    Write-Host "[LAUNCHER] $rootLauncher"
    Write-Host ''
    Write-Host '[SUCCESS] Release files collected.' -ForegroundColor Green
    $summary | ForEach-Object { Write-Host $_ }
    Write-Host ''
    Write-Host 'IMPORTANT: Review secrets, config files, and environment-specific paths before deploying.' -ForegroundColor Yellow
    exit 0
}
catch {
    Write-Host "[ERROR] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
