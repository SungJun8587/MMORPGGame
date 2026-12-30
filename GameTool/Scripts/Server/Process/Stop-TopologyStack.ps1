# Signal the current supervisor; no PID-based kills or automatic guard removal.
[CmdletBinding()]
param([switch]$WaitForExit,[ValidateRange(30,900)][int]$WaitTimeoutSec=300)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$root = Join-Path $repositoryRoot 'GameServer'
$runtime = Join-Path $root 'Runtime\TopologyStack'
$marker = Join-Path $runtime 'active.json'
if (!(Test-Path -LiteralPath $marker -PathType Leaf)) {
    if ($WaitForExit -and @(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer' -ErrorAction SilentlyContinue).Count -gt 0) {
        throw 'Game server processes exist without a topology marker. Stop via original supervisor; no forced termination.'
    }
    Write-Host 'No topology stack marker. Nothing signalled.'
    return
}
$state = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json
if ($state.SchemaVersion -ne 1 -or $state.RunId -cnotmatch '^[0-9a-f]{32}$') { throw 'Invalid stack marker; offline inspection required.' }
$supervisor = Get-Process -Id ([int]$state.SupervisorPid) -ErrorAction SilentlyContinue
if ($null -eq $supervisor -or $supervisor.StartTime.ToUniversalTime().ToString('o') -cne [string]$state.SupervisorStartedUtc) {
    throw 'Original supervisor is not running. Inspect *.process.json and recovery evidence; no automatic process takeover.'
}
$run = Join-Path $runtime $state.RunId
if (!(Test-Path -LiteralPath $run -PathType Container)) { throw 'Missing run directory; offline inspection required.' }
[IO.File]::WriteAllText((Join-Path $run 'stack.stop'),'stop')
Write-Host "Stop requested for run $($state.RunId). Check the original console for verified shutdown. This is not a shutdown confirmation."

if ($WaitForExit) {
    Write-Host "[WAIT] Waiting up to $WaitTimeoutSec seconds for original supervisor and clean marker removal."
    if (!$supervisor.WaitForExit($WaitTimeoutSec * 1000)) { throw 'Shutdown timeout. Inspect original console and recovery evidence; restart blocked.' }
    if (Test-Path -LiteralPath $marker) { throw 'Topology marker remains or another run appeared; restart blocked.' }
    if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer' -ErrorAction SilentlyContinue).Count -gt 0) {
        throw 'Server processes remain after supervisor exit; restart blocked.'
    }
    Write-Host '[STOPPED] Supervisor exited and marker removed. Next startup must still validate DB guards.'
}
