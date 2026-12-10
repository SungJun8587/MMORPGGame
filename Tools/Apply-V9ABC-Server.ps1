param([string]$Root=(Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference='Stop'
$np=Join-Path $Root 'GameData/Npc.json'
$bp=Join-Path $Root 'GameData/Block.json'
$n=Get-Content -LiteralPath $np -Raw -Encoding UTF8 | ConvertFrom-Json
$b=Get-Content -LiteralPath $bp -Raw -Encoding UTF8 | ConvertFrom-Json
$r=@($n.Npc | Where-Object {$_.Id -eq 4 -and $_.ZoneId -eq 1})
if($r.Count -ne 1 -or -not (($r[0].X -eq 215 -and $r[0].Y -eq 303) -or ($r[0].X -eq 218 -and $r[0].Y -eq 319))){throw 'Unexpected instructor coordinates; no changes written.'}
$hit=@($b.Block | Where-Object {$_.ZoneId -eq 1 -and $_.Type -eq 'Rect' -and $_.X -eq 211.6 -and $_.Y -eq 304 -and $_.W -eq 12.8 -and $_.H -eq 10})
if($hit.Count -gt 1){throw 'Duplicate training collider'}
if($hit.Count -eq 0){$b.Block=@($b.Block)+[pscustomobject]@{ZoneId=1;Type='Rect';X=211.6;Y=304;W=12.8;H=10;R=0}}
$r[0].X=218; $r[0].Y=319
$enc=New-Object System.Text.UTF8Encoding($false)
$nj=$n | ConvertTo-Json -Depth 100; $bj=$b | ConvertTo-Json -Depth 100
foreach($f in @($np,$bp)){if(-not (Test-Path -LiteralPath ($f+'.v9.bak'))){Copy-Item -LiteralPath $f -Destination ($f+'.v9.bak')}}
[IO.File]::WriteAllText($bp,$bj,$enc)
[IO.File]::WriteAllText($np,$nj,$enc)
Write-Host 'V9 server data updated. Restart server and client.'
