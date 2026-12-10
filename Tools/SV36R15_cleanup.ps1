param([string]$GameRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) 'GameServer'), [switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Resolve-Path -LiteralPath $GameRoot).Path
$ground = Join-Path $root 'GameViewer/Assets/Maps/Zone1/Ground'
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'SV36R15_manifest.json') -Raw | ConvertFrom-Json
$layers = Get-Content -LiteralPath (Join-Path $ground 'Layers.json') -Raw | ConvertFrom-Json
$backup = Join-Path $root ('SV36R15_backup_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
foreach ($item in $manifest) {
    $folder = ($item.path -split '/')[5]
    if ($layers.Layers.Folder -contains $folder) { throw "Active layer: $folder" }
    $path = Join-Path $root $item.path
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $item.sha256) { Write-Warning "Modified, skipped: $path"; continue }
    $node = Get-Item -LiteralPath $path
    $unsafe = $false
    while ($null -ne $node) { if ($node.Attributes -band [IO.FileAttributes]::ReparsePoint) { $unsafe = $true; break }; $node = if ($node -is [IO.FileInfo]) { $node.Directory } else { $node.Parent } }
    if ($unsafe) { Write-Warning "Reparse point, skipped: $path"; continue }
    Write-Host "Retire: $($item.path)"
    if ($Apply) {
        $dest = Join-Path $backup $item.path
        New-Item -ItemType Directory -Path (Split-Path -Parent $dest) -Force | Out-Null
        Move-Item -LiteralPath $path -Destination $dest
    }
}
if ($Apply) { Write-Host "Backup: $backup" } else { Write-Host 'Dry run only. Use -Apply to move files.' }
