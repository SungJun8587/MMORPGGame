# Build is handled by Tools/Deployment/Local/Start-Local.bat. Use the managed topology and wait for verified stack readiness.
[CmdletBinding()]
param([ValidateRange(30,1800)][int]$WaitTimeoutSec=600)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$runtime=Join-Path $root 'GameServer/Runtime/TopologyStack'
$marker=Join-Path $runtime 'active.json'
$client=Join-Path $root 'GameViewer/Bin/Release/GameViewer.App.exe'
$server=Join-Path $PSScriptRoot 'Start-TopologyStack.ps1'
if (!(Test-Path -LiteralPath $client -PathType Leaf)) { throw 'Build GameViewer Release first.' }
if (!(Test-Path -LiteralPath $server -PathType Leaf)) { throw 'Topology start script missing.' }
if (Test-Path -LiteralPath $marker) { throw 'Existing topology marker. Use Start-Client-Local.bat for an already verified running stack, or inspect recovery.' }
$ps=Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell/v1.0/powershell.exe'
$arguments='-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -Mode Run' -f $server
$supervisor=Start-Process -FilePath $ps -ArgumentList $arguments -WorkingDirectory $root -PassThru
$deadline=[DateTime]::UtcNow.AddSeconds($WaitTimeoutSec)
Write-Host '[WAIT] Waiting for topology stack ready receipt.'
try {
    while([DateTime]::UtcNow -lt $deadline) {
        $supervisor.Refresh()
        if ($supervisor.HasExited) { throw "Topology supervisor exited: $($supervisor.ExitCode). Client not launched." }
        if (Test-Path -LiteralPath $marker -PathType Leaf) {
            $state=Get-Content -LiteralPath $marker -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($state.SchemaVersion -ne 1 -or $state.RunId -cnotmatch '^[0-9a-f]{32}$' -or
                [int]$state.SupervisorPid -ne $supervisor.Id -or
                [string]$state.SupervisorStartedUtc -cne $supervisor.StartTime.ToUniversalTime().ToString('o')) {
                throw 'Unexpected topology marker; client launch blocked.'
            }
            $run=Join-Path $runtime $state.RunId
            $receiptPath=Join-Path $run 'stack.ready.json'
            if (Test-Path -LiteralPath $receiptPath -PathType Leaf) {
                $receipt=Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($receipt.SchemaVersion -ne 1 -or [string]$receipt.RunId -cne [string]$state.RunId -or
                    [int]$receipt.SupervisorPid -ne $supervisor.Id -or @($receipt.Children).Count -ne 3) {
                    throw 'Invalid stack ready receipt. Client launch blocked.'
                }
                foreach($item in @($receipt.Children)) {
                    $p=Get-Process -Id ([int]$item.Pid) -ErrorAction Stop
                    if ($p.StartTime.ToUniversalTime().ToString('o') -cne [string]$item.StartedUtc) { throw 'Child process identity mismatch.' }
                }
                if (Test-Path -LiteralPath (Join-Path $run 'stack.stop')) { throw 'Stop requested. Client launch blocked.' }
                $supervisor.Refresh()
                if ($supervisor.HasExited -or !(Test-Path -LiteralPath $marker -PathType Leaf)) { throw 'Stack ended before client launch.' }
                $current=Get-Content -LiteralPath $marker -Raw -Encoding UTF8 | ConvertFrom-Json
                if ([string]$current.RunId -cne [string]$state.RunId) { throw 'Topology run changed.' }
                Write-Host '[READY] Starting authenticated client.'
                $config=Join-Path $root 'GameViewer/Config/GameViewer.Local.json'
                if (!(Test-Path -LiteralPath $config -PathType Leaf)) { throw 'Local client config missing.' }
                Start-Process -FilePath $client -ArgumentList ('--config "{0}"' -f $config) -WorkingDirectory (Split-Path -Parent $client)
                return
            }
        }
        Start-Sleep -Milliseconds 500
    }
    throw 'Topology startup timeout. Client not launched. Inspect server console; if still running, use Tools/Deployment/Local/Stop-LocalStack.bat. No forced stop.'
} finally { $supervisor.Dispose() }
