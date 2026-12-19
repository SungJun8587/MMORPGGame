[CmdletBinding()]
param(
    [ValidateRange(2,20)][int]$StressRounds = 3,
    [ValidateRange(1,10)][int]$CrashRounds = 1,
    [ValidateRange(2,60)][int]$ZoneSeconds = 10,
    [ValidateRange(120,3600)][int]$StageTimeoutSeconds = 900,
    [switch]$MySql,
    [switch]$DatabaseProbes,
    [switch]$ConfirmIsolatedServices,
    [switch]$ReportSelfTest
)
$ErrorActionPreference = 'Stop'
if ($ReportSelfTest -and ($MySql -or $DatabaseProbes)) { throw 'ReportSelfTest cannot run external tests.' }
if (($MySql -or $DatabaseProbes) -and -not $ConfirmIsolatedServices) {
    throw 'External tests require -ConfirmIsolatedServices and dedicated disposable test services.'
}
if ($MySql -and [string]::IsNullOrWhiteSpace($env:GS01DA_MYSQL)) {
    throw 'Set GS01DA_MYSQL to a disposable gs01da_test database. Tests write and migrate it.'
}
if ($DatabaseProbes -and ([string]::IsNullOrWhiteSpace($env:GS01CH_MYSQL) -or
    [string]::IsNullOrWhiteSpace($env:GS01CH_REDIS_HOST))) {
    throw 'Set GS01CH_MYSQL and GS01CH_REDIS_HOST to isolated test services.'
}
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$out = Join-Path $root "Logs/GS03LR3/$stamp"
[void][IO.Directory]::CreateDirectory($out)
$reportFile = Join-Path $out 'run-status.json'
$steps = [ordered]@{}
foreach ($name in @('preflight','serverBuild','core','persistence','gateway','zone','crossDrain',
    'doctorBuild','doctorHelp','stressBuild','stress','crashBuild','crash',
    'zoneLoadBuild','zoneLoadNormal','zoneLoadBudget','relayBuild','relayBench',
    'gatewayLoadBuild','mysqlBuild','mysqlTests','databaseProbes')) {
    $steps[$name] = [ordered]@{ Status='NotRun'; ExitCode=$null; ElapsedMs=$null; Evidence=$null; Error=$null }
}
$report = [ordered]@{
    Format='GS03L-R3-1'; RunnerRevision='R3-Fix1'; Status='Running'; Started=(Get-Date).ToString('o'); Finished=$null
    MySqlRequested=[bool]$MySql; DatabaseProbesRequested=[bool]$DatabaseProbes
    OperationalReadinessVerified=$false; Error=$null; Steps=$steps
}
function Save-Report {
    # Use a fresh complete intermediate file, and an explicit backup path.
    # Windows PowerShell may bind a null backup filename as an empty string.
    $token = [Guid]::NewGuid().ToString('N')
    $tmp = $reportFile + '.' + $token + '.tmp'
    $backup = $reportFile + '.' + $token + '.previous'
    [IO.File]::WriteAllText($tmp, ($report | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($true))
    try {
        if ([IO.File]::Exists($reportFile)) {
            try {
                [IO.File]::Replace($tmp, $reportFile, $backup)
            } catch {
                # Some filesystems do not support ReplaceFile. Keep the complete
                # intermediate until the fallback copy is confirmed.
                if (-not [IO.File]::Exists($tmp)) { throw }
                Write-Warning ('Report atomic replacement unavailable; using copy: ' + $_.Exception.GetType().Name)
                [IO.File]::Copy($tmp, $reportFile, $true)
            }
        } else {
            [IO.File]::Move($tmp, $reportFile)
        }
    } catch {
        [Console]::Error.WriteLine("Report write failed. Complete snapshot if available: $tmp")
        throw
    }
    # Cleanup is best-effort, only after successfully publishing the report.
    foreach ($file in @($tmp,$backup)) {
        try { if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) } }
        catch { Write-Warning "Could not remove report intermediate: $file" }
    }
}
function Get-ErrorInfo([System.Management.Automation.ErrorRecord]$Record) {
    return [ordered]@{
        Type=$Record.Exception.GetType().FullName
        Message=$Record.Exception.Message
        Line=$Record.InvocationInfo.ScriptLineNumber
        FullyQualifiedErrorId=$Record.FullyQualifiedErrorId
    }
}
# Windows native process argument quoting. No DB connection strings are passed on the command line.
function Quote-Arg([string]$value) {
    if ($value -notmatch '[\s"]' -and $value.Length -gt 0) { return $value }
    $escaped = [regex]::Replace($value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}
function Invoke-Logged([string]$Name,[string]$Exe,[string[]]$Arguments,[int]$Timeout) {
    $stdout = Join-Path $out "$Name.stdout.log"
    $stderr = Join-Path $out "$Name.stderr.log"
    Write-Host "[$Name] Running; logs: $stdout"
    $argLine = ($Arguments | ForEach-Object { Quote-Arg $_ }) -join ' '
    $process = Start-Process -FilePath $Exe -ArgumentList $argLine -WorkingDirectory $root -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    try {
        if (-not $process.WaitForExit($Timeout * 1000)) {
            $process.Refresh()
            if (-not $process.HasExited) {
                # Terminate only this runner's timed-out child process tree.
                & taskkill.exe /PID $process.Id /T /F 2>&1 | Out-Null
                if (-not $process.WaitForExit(10000)) { throw "Timeout: $Name; child could not be stopped." }
            }
            $steps[$Name].ExitCode = 124
            throw "Timeout: $Name. Review captured stdout/stderr."
        }
        $steps[$Name].ExitCode = $process.ExitCode
        if ($process.ExitCode -ne 0) { throw "$Name failed (exit $($process.ExitCode)). Review captured stdout/stderr." }
    } finally { $process.Dispose() }
}
function Run-Step([string]$Name,[scriptblock]$Action) {
    $step = $steps[$Name]
    $step.Status = 'Running'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        Save-Report
        & $Action
        $step.Status = 'Passed'
        Write-Host "[$Name] Passed"
    } catch {
        $step.Status = 'Failed'
        $step.Error = Get-ErrorInfo $_
        throw
    } finally {
        $step.ElapsedMs = $watch.ElapsedMilliseconds
        try { Save-Report }
        catch {
            if ($step.Status -eq 'Failed') {
                [Console]::Error.WriteLine("Could not publish failed stage $Name : $($_.Exception.Message)")
            } else { $step.Status = 'Failed'; $step.Error = Get-ErrorInfo $_; throw }
        }
    }
}
function Assert-Trx([string]$Name,[int]$Minimum) {
    $path = Join-Path $out "$Name.trx"
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing TRX: $Name" }
    [xml]$doc = Get-Content -LiteralPath $path -Raw
    $counter = $doc.SelectSingleNode("//*[local-name()='ResultSummary']/*[local-name()='Counters']")
    if ($null -eq $counter) { throw "Missing TRX counters: $Name" }
    $total = [int]$counter.GetAttribute('total')
    $executed = [int]$counter.GetAttribute('executed')
    $passed = [int]$counter.GetAttribute('passed')
    $failed = [int]$counter.GetAttribute('failed')
    $steps[$Name].Evidence = [ordered]@{ Total=$total; Executed=$executed; Passed=$passed; Failed=$failed; Trx="$Name.trx" }
    if ($total -lt $Minimum -or $executed -ne $total -or $passed -ne $total -or $failed -ne 0) {
        throw "TRX failed, skipped, or below expected minimum ($Minimum): $Name"
    }
}
$props = @('-p:SkipXlsxGeneration=true','-p:CoreIsolatedOutput=true','-p:SkipMySql=false')
function Build([string]$Name,[string]$Project) {
    Run-Step $Name { Invoke-Logged $Name 'dotnet' (@('build',$Project,'-c','Release') + $props) $StageTimeoutSeconds }
}
function Test-Project([string]$Name,[string]$Project,[int]$Minimum,[string]$Filter='') {
    Run-Step $Name {
        $a = @('test',$Project,'-c','Release','--results-directory',$out,
            '--logger',"trx;LogFileName=$Name.trx",'--blame-hang-timeout','4m','--blame-hang-dump-type','none') + $props
        if ($Filter.Length -gt 0) { $a += @('--filter',$Filter) }
        Invoke-Logged $Name 'dotnet' $a $StageTimeoutSeconds
        Assert-Trx $Name $Minimum
    }
}
function Run-Tool([string]$Name,[string]$Project,[string[]]$ToolArgs) {
    Run-Step $Name {
        Invoke-Logged $Name 'dotnet' (@('run','--project',$Project,'-c','Release','--no-build') + $props + @('--') + $ToolArgs) $StageTimeoutSeconds
    }
}
$exitCode = 0
try {
    Save-Report
    if ($ReportSelfTest) {
        # Exercise creation and repeated replacement without starting any child process.
        $report.Status = 'ReportSelfTestRunning'
        Save-Report
        $readBack = Get-Content -LiteralPath $reportFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($readBack.Status -ne 'ReportSelfTestRunning') { throw 'Report self-test update mismatch.' }
        $report.Status = 'ReportSelfTestPassed'
        $report.Finished = (Get-Date).ToString('o')
        Save-Report
        $readBack = Get-Content -LiteralPath $reportFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($readBack.Status -ne 'ReportSelfTestPassed' -or -not $readBack.Finished) { throw 'Report self-test final mismatch.' }
        Write-Host "Report self-test passed (no build or tests). Results: $out"
    } else {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET 8 SDK first.' }
    Run-Step 'preflight' {
        Invoke-Logged 'preflight' 'powershell.exe' @('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-File','Tools/Test-GS03LR2.ps1') 120
    }
    Build 'serverBuild' 'GameServer/Game.sln'
    $classes = @('SendBudgetTests','ShutdownContractTests','SocketRaceTests','GS02AConnectionAdmissionTests',
      'ReceiveByteLimiterTests','SlowClientBackpressureTests','GS03JWorkerTests','DatabaseLifetimeTests',
      'NetworkBufferLifetimeTests','NetworkRateSamplerTests','DurableJournalTests','StateContractTests',
      'RuntimeDiagnosticsTests','LifecycleEdgeTests','SessionTableTests','ErrorPathTests','GS03IPoolTests',
      'ConcurrencyTests','ReentrancyAndAssetTests','FailureTests','WriteBehindVersionTests',
      'SendQueueStressTests','TlsGracefulCloseTests','PendingRequestsRaceTests','NetworkCountersTests',
      'CoreRegressionTests','TimerWheelLifetimeTests','ServiceCloseTests','BoundaryContractTests','WriteBehindMemoryTests')
    $filter = '(' + (($classes | ForEach-Object { "FullyQualifiedName~$_" }) -join '|') + ')&Category!=Integration'
    $core = 'Library/Core/Tests/Core.Tests.csproj'
    Test-Project 'core' $core 147 $filter
    Test-Project 'persistence' 'GameServer/Tests/GS01CG/Game.Persistence.GS01CG.Tests.csproj' 70
    Test-Project 'gateway' 'GameServer/Tests/GS02D/Game.Gateway.GS02D.Tests.csproj' 9
    Test-Project 'zone' 'GameServer/Tests/GS03A/Game.Zone.GS03A.Tests.csproj' 17
    Test-Project 'crossDrain' 'GameServer/Tests/GS03LR3/Game.Server.GS03LR3.Tests.csproj' 2
    $doctor = 'GameServer/Tools/JournalDoctor/Game.JournalDoctor.csproj'
    Build 'doctorBuild' $doctor
    Run-Tool 'doctorHelp' $doctor @('--help')
    $stress = 'GameServer/Tests/GS01CH/Game.Server.GS01CH.Stress.csproj'
    Build 'stressBuild' $stress
    Run-Step 'stress' {
        $stressOutput = Join-Path $out 'stress'
        Invoke-Logged 'stress' 'dotnet' (@('run','--project',$stress,'-c','Release','--no-build') + $props +
            @('--','--rounds',"$StressRounds",'--warmup','1','--requests','4096','--monsters','512','--sessions','12',
              '--journal-saves','64','--round-timeout-sec','120','--out',$stressOutput)) $StageTimeoutSeconds
        $result = Get-Content -LiteralPath (Join-Path $stressOutput 'summary.json') -Raw | ConvertFrom-Json
        if ($result.Status -ne 'Passed' -or $result.MeasuredRounds -ne $StressRounds) { throw 'Incomplete stress summary.' }
        $steps.stress.Evidence = [ordered]@{ MeasuredRounds=$result.MeasuredRounds; RetainedGrowthBytes=$result.RetainedGrowthBytes; Summary='stress/summary.json' }
    }
    $crash = 'GameServer/Tests/GS01DE/Game.Server.GS01DE.CrashHarness.csproj'
    Build 'crashBuild' $crash
    Run-Step 'crash' {
        $crashReport = Join-Path $out 'crash-report.json'
        Invoke-Logged 'crash' 'dotnet' (@('run','--project',$crash,'-c','Release','--no-build') + $props +
            @('--','--rounds',"$CrashRounds",'--report',$crashReport)) $StageTimeoutSeconds
        $result = Get-Content -LiteralPath $crashReport -Raw | ConvertFrom-Json
        $expected = 7*$CrashRounds
        if ($result.Status -ne 'Passed' -or $result.ExpectedCases -ne $expected -or $result.PassedCases -ne $expected -or
            @($result.Cases).Count -ne $expected -or @($result.Cases | Where-Object { $_.Status -ne 'Passed' }).Count -ne 0) {
            throw 'Crash harness report incomplete or failed.'
        }
        $steps.crash.Evidence = [ordered]@{ PassedCases=$result.PassedCases; Report='crash-report.json' }
    }
    $zoneLoad = 'GameServer/Tools/ZoneLoad/Game.ZoneLoad.csproj'
    Build 'zoneLoadBuild' $zoneLoad
    foreach ($scenario in @(@{ Name='zoneLoadNormal'; Rate='1000'; Budget='0' },
                             @{ Name='zoneLoadBudget'; Rate='10000'; Budget='500' })) {
        $name = $scenario.Name
        Run-Step $name {
            Invoke-Logged $name 'dotnet' (@('run','--project',$zoneLoad,'-c','Release','--no-build') + $props +
                @('--',"$ZoneSeconds",'4',$scenario.Rate,$scenario.Budget)) $StageTimeoutSeconds
            $log = Get-Content -LiteralPath (Join-Path $out "$name.stdout.log") -Raw
            $counts = [regex]::Match($log,'accepted=(\d+) rejected=(\d+) completed=(\d+)')
            $ticks = [regex]::Match($log,'ticks=(\d+)')
            $pending = [regex]::Match($log,'pendingAfterStop=(\d+)')
            if (-not $counts.Success -or -not $ticks.Success -or -not $pending.Success -or
                [long]$counts.Groups[1].Value -le 0 -or [long]$counts.Groups[1].Value -ne [long]$counts.Groups[3].Value -or
                [long]$ticks.Groups[1].Value -le 0 -or [long]$pending.Groups[1].Value -ne 0) {
                throw 'Zone load did not process work or failed to drain.'
            }
            $steps[$name].Evidence = [ordered]@{ Accepted=[long]$counts.Groups[1].Value; Rejected=[long]$counts.Groups[2].Value;
                Completed=[long]$counts.Groups[3].Value; Ticks=[long]$ticks.Groups[1].Value; PendingAfterStop=[long]$pending.Groups[1].Value }
        }
    }
    $relay = 'GameServer/Tools/RelayBenchmark/Game.RelayBenchmark.csproj'
    Build 'relayBuild' $relay
    Run-Tool 'relayBench' $relay @('100000')
    # Compile only. GatewayLoadTest connects to an externally started local Gateway.
    Build 'gatewayLoadBuild' 'GameServer/Tools/GatewayLoadTest/Game.GatewayLoadTest.csproj'
    $mysqlProject = 'GameServer/Tests/GS01DA/Game.Persistence.GS01DA.MySql.Tests.csproj'
    Build 'mysqlBuild' $mysqlProject
    if ($MySql) { Test-Project 'mysqlTests' $mysqlProject 9 }
    else { $steps.mysqlTests.Status = 'SkippedNotRequested' }
    if ($DatabaseProbes) { Test-Project 'databaseProbes' $core 2 'FullyQualifiedName~GS01CHDatabaseProbeTests&Category=Integration' }
    else { $steps.databaseProbes.Status = 'SkippedNotRequested' }
    $report.Status = 'SelectedRegressionPassed'
    Write-Host "GS03L-R3 selected regression passed. Not production authorization. Results: $out"
    }
} catch {
    $report.Status = 'Failed'
    $report.Error = Get-ErrorInfo $_
    [Console]::Error.WriteLine(('{0}: {1} (line {2})' -f $report.Error.Type,$report.Error.Message,$report.Error.Line))
    $exitCode = 1
} finally {
    $report.Finished = (Get-Date).ToString('o')
    try { Save-Report }
    catch {
        $exitCode = 1
        $report.Status = 'Failed'
        if ($null -eq $report.Error) { $report.Error = Get-ErrorInfo $_ }
        [Console]::Error.WriteLine("Final report publication failed: $($_.Exception.Message)")
        try {
            $recovery = Join-Path $out ('run-status.recovery-' + [Guid]::NewGuid().ToString('N') + '.json')
            [IO.File]::WriteAllText($recovery, ($report | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($true))
            [Console]::Error.WriteLine("Recovery report: $recovery")
        } catch { [Console]::Error.WriteLine("Recovery report write failed: $($_.Exception.Message)") }
    }
}
exit $exitCode
