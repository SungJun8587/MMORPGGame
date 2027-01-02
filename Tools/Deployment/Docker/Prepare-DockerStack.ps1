[CmdletBinding()]
param([switch]$ConfirmExclusiveUse)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$server = Join-Path $root 'GameServer'
if (!$ConfirmExclusiveUse) {
    if ((Read-Host 'All other game writers stopped? [Y/N]') -ine 'Y') { throw 'Cancelled.' }
}
$engine = & docker info --format '{{.OSType}}'
if ($LASTEXITCODE -ne 0 -or $engine -ne 'linux') { throw 'Start Docker Desktop in Linux mode first.' }
$native = Get-CimInstance Win32_Process | Where-Object { $_.Name -match '^(Game\.)?(Account|Gateway|Zone|Patch|Log)Server\.exe$' -or ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -match 'Game\.(Account|Gateway|Zone|Patch|Log)Server\.dll') }
if ($native) { throw 'Native game server detected.' }
. (Join-Path $PSScriptRoot '../Deployment-Helpers.ps1')
$deployment = Get-DeploymentPaths
$stage = Join-Path $deployment.Review ('DockerReview-' + [guid]::NewGuid().ToString('N'))
& python (Join-Path $PSScriptRoot 'Prepare-DockerConfig.py') --config (Join-Path $server 'Config') --scripts (Join-Path $root 'GameTool/Scripts/Server/Configuration') --output $stage
if ($LASTEXITCODE -ne 0) { throw 'Config generation failed.' }
$validated = $false
try {
    foreach ($name in @('Config.DockerRuntime','Config.DockerCollectors')) {
        $target = if ($name -eq 'Config.DockerRuntime') { $deployment.Runtime } else { $deployment.Collectors }
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        $generated = Join-Path $stage $name
        if (Test-Path $target) {
            foreach ($file in (Get-ChildItem -LiteralPath $generated -File)) {
                $existing = Join-Path $target $file.Name
                if (!(Test-Path $existing) -or (Get-Content $existing -Raw -Encoding UTF8 | ConvertFrom-Json | ConvertTo-Json -Depth 100 -Compress) -cne (Get-Content $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json | ConvertTo-Json -Depth 100 -Compress)) { throw "Existing config differs: $existing. Review manually; no overwrite." }
            }
        } else { Copy-Item -LiteralPath $generated -Destination $target -Recurse }
    }
    $validated = $true
} finally { if ($validated -and $deployment.CleanupReview -and (Test-Path -LiteralPath $stage)) { Remove-Item -LiteralPath $stage -Recurse -Force } }
& (Join-Path $PSScriptRoot 'Prepare-DockerSecrets.ps1')
& (Join-Path $PSScriptRoot 'Prepare-DockerCertificates.ps1')
$missing = $false
foreach ($role in @('account','gateway','zone','patch','log')) {
    & docker image inspect "mmorpg/${role}:candidate" *> $null
    if ($LASTEXITCODE -ne 0) { $missing = $true }
}
if ($missing) {
    & (Join-Path $PSScriptRoot 'Publish-DockerCandidates.ps1')
    & (Join-Path $PSScriptRoot 'Build-DockerImages.ps1')
}
& (Join-Path $PSScriptRoot 'Manage-DockerStack.ps1') -Mode Start -ConfirmExclusiveUse
