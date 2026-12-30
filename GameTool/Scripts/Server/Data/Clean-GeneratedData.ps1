[CmdletBinding()]
param([switch]$Apply,[switch]$BackupConfirmed)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$data=Join-Path $root 'GameData'
$gen=Join-Path $root 'GameServer/GameCommon/Generated'
foreach($dir in @($data,$gen)) {
    if (!(Test-Path -LiteralPath $dir -PathType Container)) { throw "Missing directory: $dir" }
    if ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point: $dir" }
}
# Only the legacy allowlist; never assume new hand-made content is regenerated.
$items=@(Get-ChildItem -LiteralPath $data -Force | Where-Object {
    if ($_.PSIsContainer) { $_.Name -ine 'Maps' }
    else { $_.Extension -ine '.xlsx' -and $_.Name -notin @('CombatPower.json','ZoneLink.json') }
})
$items+=@(Get-ChildItem -LiteralPath $gen -Force | Where-Object { $_.PSIsContainer -or $_.Name -ine 'Game.Generated.csproj' })
$items | Select-Object FullName,PSIsContainer | Format-Table -AutoSize
if (!$Apply) { Write-Host '[PLAN ONLY] Review every candidate; new hand-made JSON/assets may be listed. No deletion.'; return }
if (!$BackupConfirmed) { throw 'Explicit -BackupConfirmed required after backup and manual review.' }
if (Test-Path -LiteralPath (Join-Path $root 'GameServer/Runtime/TopologyStack/active.json')) { throw 'Topology stack active or pending recovery.' }
if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer','GameViewer.App','XlsxConverter' -ErrorAction SilentlyContinue).Count -gt 0) { throw 'Stop local game/converter processes first.' }
# Refuse links at any level rather than deleting through a junction.
foreach($item in $items) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point: $($item.FullName)" }
    if ($item.PSIsContainer) {
        $pending=New-Object 'System.Collections.Generic.Stack[System.IO.DirectoryInfo]'
        $pending.Push($item)
        while($pending.Count -gt 0) {
            foreach($child in @(Get-ChildItem -LiteralPath ($pending.Pop().FullName) -Force)) {
                if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point: $($child.FullName)" }
                if($child.PSIsContainer){$pending.Push($child)}
            }
        }
    }
}
if ((Read-Host 'Delete exactly the listed candidates after backup and review? Type DELETE') -cne 'DELETE') { Write-Host 'Cancelled.'; exit 2 }
foreach($item in $items) {
    Remove-Item -LiteralPath $item.FullName -Force -Recurse -ErrorAction Stop
}
Write-Host '[OK] Reviewed cleanup complete. No process was force-terminated.'
