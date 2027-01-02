[CmdletBinding()]
param([ValidateSet('Account','Gateway','Zone','Patch','Log','All')][string]$Server='All')
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Publish-VersionHelpers.ps1')
$root=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$lock=Enter-PublishLock
try {
    $version=[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[guid]::NewGuid().ToString('N')
    $stage=Join-Path $base ('.incomplete-'+$version)
    New-Item -ItemType Directory -Path $stage | Out-Null
    $names=if ($Server -eq 'All') {$roles} else {@($Server)}
    foreach ($name in $names) {
        & dotnet publish (Join-Path $root "GameServer/${name}Server/Game.${name}Server.csproj") -c Release -r linux-x64 --self-contained false -o (Join-Path $stage "${name}Server")
        if ($LASTEXITCODE -ne 0) { throw "Publish failed; retained: $stage" }
    }
    if ($Server -ne 'All') { Write-Host "[PARTIAL] $stage"; return }
    if (!(Test-Complete $stage)) { throw 'Incomplete artifacts.' }
    $commit='unknown'
    if (Get-Command git -ErrorAction SilentlyContinue) { $g=& git -C $root rev-parse HEAD 2>$null; if ($LASTEXITCODE -eq 0) {$commit=[string]$g} }
    $m=[ordered]@{SchemaVersion=1;Version=$version;State='Complete';CreatedUtc=[DateTime]::UtcNow.ToString('o');GitCommit=$commit;Files=@(Get-ArtifactInventory $stage)}
    $m | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stage 'publish-manifest.json') -Encoding UTF8
    $out=Join-Path $base $version
    Move-Item -LiteralPath $stage -Destination $out
    Write-Host "[PASS] Candidate artifacts: $out"
} finally {$lock.Dispose()}
