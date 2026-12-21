[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$IncludeViewerApp,
    [switch]$IncludeCoreTests,
    [string]$RepositoryRoot = ''
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../../..'))
} else {
    $root = [IO.Path]::GetFullPath($RepositoryRoot)
}
$gameRoot = Join-Path $root 'GameServer'
if (!(Test-Path -LiteralPath (Join-Path $gameRoot 'Game.sln') -PathType Leaf)) { throw 'GameServer/Game.sln not found.' }
function Invoke-Dotnet {
    param([string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE): $($Arguments -join ' ')" }
}
$projects = @(
    'GameTest/AccountTests/Game.AccountTests.csproj',
    'GameTest/TravelTests/Game.TravelTests.csproj',
    'GameTest/MapCore.Tests/Game.MapCore.Tests.csproj',
    'GameTest/XlsxConverter.Test/XlsxConverter.Tests.csproj',
    'GameTest/GameViewer.Tests/GameViewer.Tests.csproj'
)
$required = @('Util/DurableOperationJournal.cs', 'Data/OperationLedger.cs', 'Tests/Core.Tests.csproj')
foreach ($file in $required) {
    if (!(Test-Path (Join-Path $root "Library/Core/$file"))) { throw "Required upgraded Core file missing: $file. Apply Core_stage2F_hotfix or compatible newer Core first." }
}
$worker = Get-Content (Join-Path $root 'Library/Core/Util/WriteBehindWorker.cs') -Raw
if ($worker -notmatch 'FlushKeyWithoutLoss' -or $worker -notmatch 'compareVersion') { throw 'Incompatible Core WriteBehindWorker.' }
# Never inherit a database integration test connection into this runner.
$previousDb = [Environment]::GetEnvironmentVariable('CORE_DATA_TEST_DB', 'Process')
Push-Location $gameRoot
try {
    [Environment]::SetEnvironmentVariable('CORE_DATA_TEST_DB', $null, 'Process')
    Invoke-Dotnet -Arguments @('build', 'Game.sln', '-c', $Configuration, '-p:SkipXlsxGeneration=true', '-m:1')
    foreach ($project in $projects) {
        # Project entries are repository-root relative, not GameServer-relative.
        $projectPath = Join-Path $root $project
        if (!(Test-Path -LiteralPath $projectPath -PathType Leaf)) {
            throw "Required regression test project missing: $project ($projectPath)"
        }
        Invoke-Dotnet -Arguments @('run', '--project', $projectPath, '-c', $Configuration, '-p:SkipXlsxGeneration=true')
    }
    if ($IncludeCoreTests) {
        Invoke-Dotnet -Arguments @('test', '../Library/Core/Tests/Core.Tests.csproj', '-c', $Configuration, '-m:1')
    }
    if ($IncludeViewerApp) {
        Invoke-Dotnet -Arguments @('build', '../GameViewer/GameViewer.sln', '-c', $Configuration, '-m:1')
    }
    Write-Host 'Selected build and regression checks passed.'
}
finally {
    [Environment]::SetEnvironmentVariable('CORE_DATA_TEST_DB', $previousDb, 'Process')
    Pop-Location
}
