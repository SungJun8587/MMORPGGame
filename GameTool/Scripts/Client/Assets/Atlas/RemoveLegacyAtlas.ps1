param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$maps = Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../../..'))) 'GameViewer/Assets/Maps'
$meta = Get-Content -Raw (Join-Path $maps 'Atlas.json') | ConvertFrom-Json
if ($meta.Image -eq 'Atlas.png' -or -not $meta.AdditionalImages) { throw 'Split atlas not installed' }
foreach ($page in (@($meta.Image) + @($meta.AdditionalImages))) { if (-not (Test-Path -LiteralPath (Join-Path $maps $page) -PathType Leaf)) { throw "Missing page: $page" } }
$old = Join-Path $maps 'Atlas.png'
if (Test-Path -LiteralPath $old) {
 if ((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -ne 'a9b01bc2818ef389666991210def4d178db0e2975491280504460affecf1553a') { throw 'Old atlas differs from cleanup baseline; retain it for review' }
 if ($Apply) { Remove-Item -LiteralPath $old } else { Write-Output "Would remove $old" }
}
