[CmdletBinding()]
param([switch]$Apply,[ValidateRange(2,1000)][int]$Keep=5,[ValidateRange(1,3650)][int]$Days=30)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Publish-VersionHelpers.ps1')
$lock=Enter-PublishLock
try {
    $images=@(Get-DockerInventory)
    $versions=@(Get-ChildItem -LiteralPath $base -Directory | Where-Object {$_.Name -match '^\d{8}-\d{6}-[0-9a-f]{32}$'} | Sort-Object Name -Descending)
    $plan=@(foreach ($d in ($versions | Select-Object -Skip $Keep)) {
        $m=Get-VersionManifest $d.FullName
        if ([DateTimeOffset]::Parse($m.CreatedUtc).UtcDateTime -gt [DateTime]::UtcNow.AddDays(-$Days)) {continue}
        if (@($images | Where-Object Version -eq $d.Name).Count) {continue}
        $d
    })
    foreach ($d in $plan) {Write-Host "[PLAN] $($d.FullName)"}
    if (!$Apply) {Write-Host '[PREVIEW] No deletion. Legacy and partial directories retained.';return}
    if (!$plan.Count) {Write-Host '[PASS] Nothing to clean.';return}
    if ((Read-Host 'No concurrent external Docker build or publish? Delete listed versions? [Y/N]') -ine 'Y') {return}
    $images=@(Get-DockerInventory)
    foreach ($d in $plan) {
        if (@($images | Where-Object Version -eq $d.Name).Count) {throw 'Image reference changed.'}
        $null=Get-VersionManifest $d.FullName
        Add-Content -LiteralPath (Join-Path $base 'cleanup.log') -Value "$([DateTime]::UtcNow.ToString('o')) DELETE $($d.Name)"
        Remove-Item -LiteralPath $d.FullName -Recurse -Force
    }
} finally {$lock.Dispose()}
