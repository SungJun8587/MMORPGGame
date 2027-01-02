[CmdletBinding()]
param(
    [Parameter(Position=0)][ValidateSet('Local','Docker','Direct','Demo')][string]$Mode='Local',
    [string]$RepositoryRoot='',
    [switch]$Build,
    [switch]$NoRestore,
    [switch]$BinLog
)
$ErrorActionPreference='Stop'
try {
    if (!$RepositoryRoot) { $RepositoryRoot=Join-Path $PSScriptRoot '../../../..' }
    $root=(Resolve-Path -LiteralPath $RepositoryRoot).Path
    $client=Join-Path $root 'GameViewer/Bin/Release'
    $exe=Join-Path $client 'GameViewer.App.exe'
    $marker=Join-Path $root 'GameServer/Runtime/TopologyStack/active.json'
    if ($Mode -in @('Local','Direct')) {
        if ($Mode -eq 'Direct' -and (Test-Path -LiteralPath $marker)) { throw 'Managed topology detected. Direct requires a separate development server.' }
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            $running=@(& docker ps -q --filter 'label=com.docker.compose.project=mmorpg-local' 2>$null)
            if ($LASTEXITCODE -ne 0) { throw 'Cannot verify Docker state. Check Docker Desktop before using Local or Direct.' }
            if ($running.Count -gt 0) { throw 'Docker game stack running. Use Docker mode.' }
        }
    }
    if ($Mode -eq 'Docker' -and (Test-Path -LiteralPath $marker)) { throw 'Local topology marker exists. Inspect local stack before Docker connection.' }
    if ($Build) {
        $builder=Join-Path $PSScriptRoot '../Build/Build-GameViewer.ps1'
        $buildArgs=@('-RepositoryRoot',$root,'-Configuration','Release')
        if ($NoRestore) { $buildArgs+='-NoRestore' }
        if ($BinLog) { $buildArgs+='-BinLog' }
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $builder @buildArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Build GameViewer Release first.' }
    if ($Mode -eq 'Demo') { $arguments='--demo' }
    else {
        $name="GameViewer.$Mode.json"
        $config=Join-Path $root "GameViewer/Config/$name"
        if (!(Test-Path -LiteralPath $config -PathType Leaf)) { $config=Join-Path $client "Config/$name" }
        if (!(Test-Path -LiteralPath $config -PathType Leaf)) { throw "Missing config: $name" }
        $cfg=Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($cfg.UseAccount -isnot [bool] -or $cfg.UseAccount -ne ($Mode -ne 'Direct')) { throw "Unexpected UseAccount in $name" }
        $arguments='--config "{0}"' -f $config
    }
    Write-Host "[START] GameViewer $Mode"
    Start-Process -FilePath $exe -WorkingDirectory $client -ArgumentList $arguments -ErrorAction Stop
    exit 0
} catch { Write-Host ('[ERROR] '+$_.Exception.Message); exit 1 }
