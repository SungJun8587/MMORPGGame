param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$p = Join-Path $Root 'GameData/Npc.json'
$d = Get-Content -LiteralPath $p -Raw -Encoding UTF8 | ConvertFrom-Json
$rows = @($d.Npc | Where-Object { $_.Id -eq 5 -and $_.ZoneId -eq 1 })
if ($rows.Count -ne 1 -or $rows[0].X -ne 390 -or $rows[0].Y -notin @(110,116)) { throw 'Unexpected NPC record; no changes written.' }
if ($rows[0].Y -eq 116) { Write-Host 'Already applied'; exit 0 }
Copy-Item -LiteralPath $p -Destination ($p + '.v8a.bak') -ErrorAction Stop
$rows[0].Y = 116
$json = $d | ConvertTo-Json -Depth 100
[System.IO.File]::WriteAllText($p, $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host 'NPC 5 moved to (390,116). Restart server and client.'
