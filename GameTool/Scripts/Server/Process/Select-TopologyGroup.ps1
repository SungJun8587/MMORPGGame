[CmdletBinding()]
param([Parameter(Mandatory=$true)][int]$GroupId, [int]$ChannelId=1, [switch]$Apply)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path
$config = Join-Path $repo 'GameServer/Config/ServerTopology.json'
$t = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
$g = @($t.Groups | Where-Object { $_.GroupId -eq $GroupId })
if ($g.Count -ne 1) { throw 'Group not uniquely registered.' }
$c = @($g[0].Channels | Where-Object { $_.ChannelId -eq $ChannelId })
if ($c.Count -ne 1) { throw 'Channel not uniquely registered.' }
$w = @($c[0].Gateways)
if ($w.Count -ne 1) { throw 'Exactly one Gateway required.' }
[pscustomobject]@{
    GroupId=$GroupId; ChannelId=$ChannelId; GatewayId=$w[0].GatewayId
    GameDB=$g[0].GameDB; Redis=$g[0].Redis
    AccountEndpoint=$t.Global.AccountServer.Endpoint
    Host=$w[0].Host; ClientPort=$w[0].ClientPort; ZonePort=$w[0].ZonePort
    Enabled=($g[0].Enabled -eq $true -and $c[0].Enabled -eq $true)
} | Format-List
if (!$Apply) {
    Write-Host '[PREVIEW] No configuration changed. No server or client started.'
    return
}
# Configuration selection only; runtime guards remain unchanged.
$runtime = Join-Path $repo 'GameServer/Runtime/TopologyStack'
[IO.Directory]::CreateDirectory($runtime) | Out-Null
$lock = $null
$temp = $null
try {
    $lock = [IO.File]::Open((Join-Path $runtime 'supervisor.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    if (Test-Path -LiteralPath (Join-Path $runtime 'active.json')) { throw 'Unresolved prior run. Configuration unchanged.' }
    if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer','Game.PatchServer' -ErrorAction SilentlyContinue).Count -gt 0) { throw 'Stop all game servers before changing configuration.' }
    # Reload under lock; do not overwrite a configuration changed since preview.
    $original = [IO.File]::ReadAllText($config)
    $current = $original | ConvertFrom-Json
    $targetGroup = @($current.Groups | Where-Object { $_.GroupId -eq $GroupId })
    if ($targetGroup.Count -ne 1) { throw 'Group not uniquely registered.' }
    $targetChannel = @($targetGroup[0].Channels | Where-Object { $_.ChannelId -eq $ChannelId })
    if ($targetChannel.Count -ne 1) { throw 'Channel not uniquely registered.' }
    $gateways = @($targetChannel[0].Gateways)
    $zones = @($targetChannel[0].Zones)
    if ($gateways.Count -ne 1 -or $zones.Count -ne 1 -or $zones[0].ZoneId -ne 1 -or $zones[0].GatewayId -ne $gateways[0].GatewayId) { throw 'Selection requires exactly one Gateway and its Zone1.' }
    foreach ($group in $current.Groups) {
        $group.Enabled = ($group.GroupId -eq $GroupId)
        foreach ($channel in $group.Channels) {
            $channel.Enabled = ($group.GroupId -eq $GroupId -and $channel.ChannelId -eq $ChannelId)
        }
    }
    $backupDir = Join-Path $runtime 'ConfigBackups'
    [IO.Directory]::CreateDirectory($backupDir) | Out-Null
    $backup = Join-Path $backupDir ('ServerTopology-' + [Guid]::NewGuid().ToString('N') + '.json')
    $temp = $config + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $json = $current | ConvertTo-Json -Depth 100
    [IO.File]::WriteAllText($temp, $json + [Environment]::NewLine, (New-Object System.Text.UTF8Encoding($false)))
    if ([IO.File]::ReadAllText($config) -cne $original) { throw 'Configuration changed during selection.' }
    [IO.File]::Replace($temp, $config, $backup)
    Write-Host "[APPLIED] Group=$GroupId Channel=$ChannelId"
    Write-Host "[BACKUP] $backup"
    if ($GroupId -ne 1 -or $ChannelId -ne 1) { Write-Warning 'Selection saved for validation only. Runtime still blocks this route. Select group 1/channel 1 before starting servers.' }
} finally {
    if ($temp -and (Test-Path -LiteralPath $temp)) { Remove-Item -LiteralPath $temp -Force }
    if ($lock) { $lock.Dispose() }
}
