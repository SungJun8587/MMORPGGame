[CmdletBinding()]
param([string]$RedisContainer='redis7',[string]$RedisHost='127.0.0.1',[int]$RedisPort=16379,[int]$RedisDatabase=1,[string]$DataDirectory="$env:LOCALAPPDATA\MMORPGGame\DockerStack")
$ErrorActionPreference='Stop'
$running = & docker ps --format '{{.Names}} {{.Image}}'
if ($LASTEXITCODE -ne 0) { throw 'Docker inspection failed.' }
$running | Write-Host
$local = @($running | Where-Object { $_ -match 'mmorpg-local|mmorpg/(account|gateway|zone|patch|log)' })
$native = @(Get-CimInstance Win32_Process | Where-Object { $_.Name -match '^(Game\.)?(Account|Gateway|Zone|Patch|Log)Server\.exe$' -or ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -match 'Game\.(Account|Gateway|Zone|Patch|Log)Server\.dll') })
if ($local.Count -or $native.Count) { throw 'Local game writers may still be running. Stop them before recovery.' }
Write-Host '[PASS] No matching local game processes detected (not an external fence).'
$root=Join-Path $DataDirectory 'recovery'
if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'Recovery directory missing.' }
$files=@(Get-ChildItem -LiteralPath $root -Recurse -Force -File)
$files | Select-Object FullName,Length,LastWriteTime | Format-List
if (@($files | Where-Object { $_.Name -ne 'recovery.lock' -or $_.Length -ne 0 }).Count) { throw 'Recovery files require inspection.' }
$key='mmorpg:world:1:gateway:101:lease'
if ($RedisContainer) {
    $state = & docker inspect --format '{{.State.Running}}' $RedisContainer
    if ($LASTEXITCODE -ne 0 -or $state -ne 'true') { throw 'Configured Redis container is not running.' }
    $ttl = & docker exec $RedisContainer redis-cli -p $RedisPort -n $RedisDatabase --raw PTTL $key
} else {
    if (!(Get-Command redis-cli -ErrorAction SilentlyContinue)) { throw 'redis-cli missing.' }
    $ttl = & redis-cli -h $RedisHost -p $RedisPort -n $RedisDatabase --raw PTTL $key
}
if ($LASTEXITCODE -ne 0 -or "$ttl" -notmatch '^-?\d+$') { throw 'Redis query failed; check authentication and connectivity.' }
Write-Host "[REDIS] PTTL=$ttl"
if ("$ttl" -ne '-2') { throw 'Lease still exists; do not clear claim.' }
Write-Host '[PASS] Gateway lease absent at observation time.'
Write-Warning 'External fencing and complete SQL inventory remain mandatory. No claim was modified.'
