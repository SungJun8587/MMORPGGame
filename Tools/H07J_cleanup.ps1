param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$ground = Join-Path $root 'GameViewer/Assets/Maps/Zone1/Ground'
$catalog = Get-Content -LiteralPath (Join-Path $ground 'Layers.json') -Raw | ConvertFrom-Json
if (@($catalog.Layers | Where-Object { $_.Folder -eq 'BambooPlaza' }).Count -ne 0) { throw 'BambooPlaza is still registered.' }
$files = @{'Landscape.json'='b37302ec2a2810f93cfa688d12f12559b9f67fd879f95cfa1dc01916e300370a'; '000_000.png'='baa3e58b2cfae0ae502aa65a35ff9f2f6239792822307633158f455e08823dbd'}
foreach ($name in $files.Keys) {
    $path = Join-Path (Join-Path $ground 'BambooPlaza') $name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $files[$name]) { throw "Modified asset: $path" }
}
foreach ($name in $files.Keys) {
    $path = Join-Path (Join-Path $ground 'BambooPlaza') $name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    if ($Apply) { Remove-Item -LiteralPath $path; Write-Output "Removed: $path" } else { Write-Output "Candidate: $path" }
}
