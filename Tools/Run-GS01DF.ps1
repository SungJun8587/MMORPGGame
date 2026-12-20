[CmdletBinding()]
param(
    [switch]$PreflightOnly,
    [switch]$MySql,
    [ValidateRange(1,10)][int]$CrashRounds = 1,
    [ValidateRange(2,50)][int]$StressRounds = 3,
    [ValidateRange(1,10)][int]$StressWarmup = 1,
    [ValidateRange(2,1024)][int]$JournalSaves = 64,
    [string]$OutputDirectory = "",
    [string]$GatewayConfigPath = ""
)

$ErrorActionPreference = "Stop"
if ($PreflightOnly -and $MySql) { throw "PreflightOnly cannot run MySQL tests." }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
if (-not [string]::IsNullOrWhiteSpace($GatewayConfigPath)) {
    $GatewayConfigPath = [IO.Path]::GetFullPath($GatewayConfigPath)
}
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $suffix = [Guid]::NewGuid().ToString("N").Substring(0,8)
    $OutputDirectory = Join-Path $root "Logs/GS01DF/$stamp-$suffix"
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw "Use a new output directory." }
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($OutputDirectory))
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$statusPath = Join-Path $OutputDirectory "run-status.json"
$status = [ordered]@{
    Status = "Running"; Started = (Get-Date).ToString("o"); PreflightOnly = [bool]$PreflightOnly
    MySqlRequested = [bool]$MySql; MySqlVerified = $false
    CrashRounds = $CrashRounds; StressRounds = $StressRounds
    Steps = [ordered]@{
        preflight="NotRun"; serverBuild="NotRun"; doctorBuild="NotRun"; doctorHelp="NotRun"
        coreRegression="NotRun"; persistenceRegression="NotRun"; stressBuild="NotRun"; stress="NotRun"
        crashBuild="NotRun"; crash="NotRun"; mysql="NotRun"
    }
}
function Save-Status { $status | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $statusPath -Encoding UTF8 }
function Invoke-Dotnet([string[]]$Arguments,[string]$Label) {
    Write-Host "[$Label]"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Label failed with dotnet exit $LASTEXITCODE. Check test reports/console." }
}
function Assert-Trx([string]$Name,[int]$Minimum) {
    $path = Join-Path $OutputDirectory $Name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing test report: $Name" }
    [xml]$trx = Get-Content -LiteralPath $path -Raw
    $counts = $trx.SelectSingleNode("//*[local-name()='Counters']")
    if ($null -eq $counts -or [int]$counts.GetAttribute("executed") -lt $Minimum -or
        [int]$counts.GetAttribute("passed") -lt $Minimum -or
        [int]$counts.GetAttribute("failed") -ne 0 -or
        [int]$counts.GetAttribute("total") -ne [int]$counts.GetAttribute("passed")) {
        throw "Test report failed, skipped tests, or too few passing cases: $Name"
    }
}
function Run-Stage([string]$Name,[scriptblock]$Action) {
    $status.Steps[$Name] = "Running"
    Save-Status
    try {
        & $Action
        $status.Steps[$Name] = "Passed"
    } catch {
        $status.Steps[$Name] = "Failed"
        throw
    } finally { Save-Status }
}

Save-Status
Push-Location $root
try {
    Run-Stage "preflight" {
        $verify = Join-Path $PSScriptRoot "Test-GS01DFPatch.ps1"
        & $verify -Mode After -TargetRoot $root -ReportPath (Join-Path $OutputDirectory "preflight.json") -GatewayConfigPath $GatewayConfigPath
        $report = Get-Content -LiteralPath (Join-Path $OutputDirectory "preflight.json") -Raw | ConvertFrom-Json
        if ($report.Status -ne "Passed") { throw "Patch preflight failed." }
    }
    if ($PreflightOnly) {
        foreach ($name in @($status.Steps.Keys)) {
            if ($name -ne "preflight") { $status.Steps[$name] = "Skipped" }
        }
        $status.Status = "PreflightOnlyPassed"
        Write-Host "Static preflight complete. No build/test was run. Results: $OutputDirectory"
        exit 0
    }

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "Install the .NET 8 SDK first." }
    if ($MySql -and [string]::IsNullOrWhiteSpace($env:GS01DA_MYSQL)) {
        throw "Set GS01DA_MYSQL to a disposable gs01da_test database. Never use production."
    }
    # Build with the already generated protocol/data files. Do not invoke Xlsx
    # generation or start the actual game servers or production databases.
    $props = @("-p:SkipXlsxGeneration=true","-p:CoreIsolatedOutput=true","-p:SkipMySql=false")
    $testArgs = @("-c","Release","--results-directory",$OutputDirectory,
        "--blame-hang-timeout","4m","--blame-hang-dump-type","none") + $props
    $coreProject = "Library/Core/Tests/Core.Tests.csproj"
    $persistProject = "GameServer/Tests/GS01CG/Game.Persistence.GS01CG.Tests.csproj"
    $dbProject = "GameServer/Tests/GS01DA/Game.Persistence.GS01DA.MySql.Tests.csproj"
    $doctorProject = "GameServer/Tools/JournalDoctor/Game.JournalDoctor.csproj"
    $stressProject = "GameServer/Tests/GS01CH/Game.Server.GS01CH.Stress.csproj"
    $crashProject = "GameServer/Tests/GS01DE/Game.Server.GS01DE.CrashHarness.csproj"

    Run-Stage "serverBuild" {
        Invoke-Dotnet (@("build","GameServer/Game.sln","-c","Release") + $props) "Game server Release build"
    }
    Run-Stage "doctorBuild" {
        Invoke-Dotnet (@("build",$doctorProject,"-c","Release") + $props) "JournalDoctor build"
    }
    Run-Stage "doctorHelp" {
        $dll = "GameServer/Tools/JournalDoctor/bin/Release/net8.0/Game.JournalDoctor.dll"
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "JournalDoctor output not found." }
        Invoke-Dotnet @($dll,"--help") "JournalDoctor help-only smoke test"
    }
    Run-Stage "coreRegression" {
        # Allowlist deliberately avoids unrelated integration tests that could
        # connect to external services or use game data.
        $filter = (@(
            "SendQueueStressTests","NetworkBufferLifetimeTests","PendingRequestsRaceTests",
            "SessionTableTests","SocketRaceTests","TimerWheelLifetimeTests","DatabaseLifetimeTests",
            "WriteBehindMemoryTests","WriteBehindVersionTests","DurableJournalTests"
        ) | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
        Invoke-Dotnet (@("test",$coreProject,"--filter",$filter,"--logger","trx;LogFileName=core.trx") + $testArgs) "Core regression"
        Assert-Trx "core.trx" 33
    }
    Run-Stage "persistenceRegression" {
        Invoke-Dotnet (@("test",$persistProject,"--logger","trx;LogFileName=persistence.trx") + $testArgs) "A-E persistence regression"
        Assert-Trx "persistence.trx" 70
    }
    Run-Stage "stressBuild" {
        Invoke-Dotnet (@("build",$stressProject,"-c","Release") + $props) "GS01CH stress build"
    }
    Run-Stage "stress" {
        $dll = "GameServer/Tests/GS01CH/bin/Release/net8.0/Game.Server.GS01CH.Stress.dll"
        $out = Join-Path $OutputDirectory "stress"
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Stress output not found." }
        Invoke-Dotnet @($dll,"--rounds","$StressRounds","--warmup","$StressWarmup","--requests","4096",
            "--monsters","512","--sessions","12","--journal-saves","$JournalSaves",
            "--round-timeout-sec","120","--out",$out) "GS01CH stress"
        $summary = Get-Content -LiteralPath (Join-Path $out "summary.json") -Raw | ConvertFrom-Json
        if ($summary.Status -ne "Passed" -or $summary.MeasuredRounds -ne $StressRounds) {
            throw "Stress result incomplete or failed."
        }
    }
    Run-Stage "crashBuild" {
        Invoke-Dotnet (@("build",$crashProject,"-c","Release") + $props) "GS01DE crash harness build"
    }
    Run-Stage "crash" {
        $dll = "GameServer/Tests/GS01DE/bin/Release/net8.0/Game.Server.GS01DE.CrashHarness.dll"
        $path = Join-Path $OutputDirectory "crash-report.json"
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Crash harness output not found." }
        Invoke-Dotnet @($dll,"--rounds","$CrashRounds","--report",$path) "GS01DE child-process crash tests"
        $report = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        if ($report.Status -ne "Passed" -or $report.ExpectedCases -ne (7*$CrashRounds) -or
            $report.PassedCases -ne (7*$CrashRounds) -or @($report.Cases).Count -ne (7*$CrashRounds) -or
            @($report.Cases | Where-Object { $_.Status -ne "Passed" }).Count -ne 0) {
            throw "Crash harness report incomplete or failed."
        }
    }
    if ($MySql) {
        Run-Stage "mysql" {
            # Existing tests enforce the gs01da_test database name prefix.
            Invoke-Dotnet (@("test",$dbProject,"--logger","trx;LogFileName=mysql.trx") + $testArgs) "A-E disposable MySQL integration"
            Assert-Trx "mysql.trx" 9
        }
        $status.MySqlVerified = $true
        $status.Status = "TestsPassedIncludingMySql"
    } else {
        $status.Steps.mysql = "Skipped"
        $status.Status = "TestsPassedWithoutMySql"
    }
    Write-Host ("GS01DF {0}. Not production deployment authorization. Results: {1}" -f $status.Status,$OutputDirectory)
    exit 0
} catch {
    $status.Status = "Failed"
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
} finally {
    $status["Finished"] = (Get-Date).ToString("o")
    Save-Status
    Pop-Location
}
