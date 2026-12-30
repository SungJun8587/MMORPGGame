[CmdletBinding()]
param([ValidateSet('Server','All')][string]$Mode = 'Server', [switch]$Confirmed)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)))
$serverRoot = [IO.Path]::GetFullPath((Join-Path $root 'GameServer')) + '\'
if (Test-Path -LiteralPath (Join-Path $serverRoot 'Runtime/TopologyStack/active.json')) { throw 'Topology stack active or recovery pending. Use ordered TopologyStack shutdown; no forced termination.' }
$clientRoot = [IO.Path]::GetFullPath((Join-Path $root 'GameViewer')) + '\'
$names = @('Game.ZoneServer','Game.GatewayServer','Game.AccountServer')
if ($Mode -eq 'All') { $names = @('GameViewer.App') + $names }
$targets = @()
foreach ($name in $names) {
    foreach ($p in @(Get-Process -Name $name -ErrorAction SilentlyContinue)) {
        try { $path = $p.Path } catch { $path = $null }
        if (!$path) { throw "Cannot verify executable path for PID $($p.Id). No processes stopped." }
        $prefix = if ($name -eq 'GameViewer.App') { $clientRoot } else { $serverRoot }
        if ($path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $targets += $p }
    }
}
if (!$targets.Count) { Write-Host '[OK] No matching local processes.'; exit 0 }
$targets | Select-Object Id, ProcessName, Path | Format-Table -AutoSize
Write-Warning 'Forced shutdown may lose unsaved game data.'
if (-not $Confirmed -and (Read-Host 'Stop selected local processes? [Y/N]').Trim() -ine 'Y') { Write-Host 'Cancelled.'; exit 2 }
foreach ($p in $targets) {
    if (!$p.HasExited) { Stop-Process -InputObject $p -Force; if (!$p.WaitForExit(10000)) { throw "Process did not exit: $($p.Id)" } }
}
Write-Host '[OK] Selected local processes stopped.'
