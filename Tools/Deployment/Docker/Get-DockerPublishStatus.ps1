$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Publish-VersionHelpers.ps1')
$lock=Enter-PublishLock
try {
    $images=@(Get-DockerInventory)
    $images | Where-Object {$_.Tags -match 'mmorpg/' -or $_.Version} | Format-Table -AutoSize
    Get-ChildItem -LiteralPath $base -Directory -Force | ForEach-Object {
        $d=$_; $files=@(Get-ArtifactInventory $d.FullName)
        [pscustomobject]@{Version=$d.Name;MiB=[math]::Round((($files | Measure-Object Bytes -Sum).Sum)/1MB,2);State=if ($d.Name -match '^\.incomplete-') {'Partial'} elseif (Test-Path (Join-Path $d.FullName 'publish-manifest.json')) {'Manifest'} else {'Legacy'};ImageRefs=@($images | Where-Object Version -eq $d.Name).Count}
    } | Format-Table -AutoSize
} finally {$lock.Dispose()}
