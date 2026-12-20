[CmdletBinding()]
param(
    [ValidateRange(2,500)][int]$Rounds = 5,
    [ValidateRange(1,20)][int]$Warmup = 2,
    [ValidateRange(16,100000)][int]$Requests = 4096,
    [ValidateRange(16,10000)][int]$Monsters = 512,
    [ValidateRange(1,128)][int]$Sessions = 12,
    [ValidateRange(2,1024)][int]$JournalSaves = 64,
    [ValidateRange(15,900)][int]$RoundTimeoutSeconds = 120,
    [ValidateRange(0,65536)][double]$MaxRetainedGrowthMiB = 0,
    [string]$OutputDirectory = "",
    [switch]$SkipCoreRegression,
    [switch]$SkipPersistenceRegression,
    [switch]$DatabaseProbes
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = (Get-Date).ToString("yyyyMMdd-HHmmss")
    $suffix = [Guid]::NewGuid().ToString("N").Substring(0,8)
    $OutputDirectory = Join-Path $root "Logs/GS01CH/$stamp-$suffix"
}
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path $OutputDirectory) {
    throw "Use a new result directory: $OutputDirectory"
}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$statusFile = Join-Path $OutputDirectory "run-status.json"
$status = [ordered]@{
    Status="Running"; Started=(Get-Date).ToString("o"); Output=$OutputDirectory
    Steps=[ordered]@{
        core="NotRun"; persistence="NotRun"; stressBuild="NotRun"; stress="NotRun"; databaseProbes="NotRun"
    }
}
function Save-Status {
    $status | ConvertTo-Json -Depth 5 | Set-Content -Path $statusFile -Encoding UTF8
}
function Invoke-Dotnet([string[]]$Arguments, [string]$Label) {
    Write-Host "[$Label] dotnet $($Arguments -join ' ')"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Label failed with exit code $LASTEXITCODE. Check console/TRX/JSONL."
    }
}
function Assert-Trx([string]$Name, [int]$MinimumExecuted = 1) {
    $file = Join-Path $OutputDirectory $Name
    if (-not (Test-Path -LiteralPath $file)) { throw "Missing test report $Name" }
    [xml]$report = Get-Content -LiteralPath $file -Raw
    $counts = $report.SelectSingleNode("//*[local-name()='Counters']")
    if ($null -eq $counts -or [int]$counts.GetAttribute("executed") -lt $MinimumExecuted -or
        [int]$counts.GetAttribute("failed") -ne 0) {
        throw "Test report failed or contained too few executed tests: $Name"
    }
}
function Run-Stage([string]$Name, [scriptblock]$Action) {
    $status.Steps[$Name] = "Running"
    Save-Status
    try {
        & $Action
        $status.Steps[$Name] = "Passed"
    } catch {
        $status.Steps[$Name] = "Failed"
        throw
    } finally {
        Save-Status
    }
}

Save-Status
Push-Location $root
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Install the .NET 8 SDK before running GS01CH."
    }
    $coreProject = "Library/Core/Tests/Core.Tests.csproj"
    $persistProject = "GameServer/Tests/GS01CG/Game.Persistence.GS01CG.Tests.csproj"
    $stressProject = "GameServer/Tests/GS01CH/Game.Server.GS01CH.Stress.csproj"
    $buildProps = @("-p:SkipXlsxGeneration=true", "-p:CoreIsolatedOutput=true")
    $testArgs = @("-c","Release","--results-directory",$OutputDirectory,
        "--blame-hang-timeout","2m","--blame-hang-dump-type","none") + $buildProps
    if ($SkipCoreRegression) { $status.Steps.core = "Skipped" }
    else {
        Run-Stage "core" {
            # Explicit allowlist: do not run unrelated or mutating integration tests.
            $filter = (@(
                "SendQueueStressTests","NetworkBufferLifetimeTests","PendingRequestsRaceTests",
                "SessionTableTests","SocketRaceTests","TimerWheelLifetimeTests","DatabaseLifetimeTests",
                "WriteBehindMemoryTests","WriteBehindVersionTests","DurableJournalTests"
            ) | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
            Invoke-Dotnet (@("test",$coreProject,"--filter",$filter,"--logger","trx;LogFileName=core.trx") + $testArgs) "Core regression"
            Assert-Trx "core.trx" 10
        }
    }
    if ($SkipPersistenceRegression) { $status.Steps.persistence = "Skipped" }
    else {
        Run-Stage "persistence" {
            Invoke-Dotnet (@("test",$persistProject,"--logger","trx;LogFileName=persistence.trx") + $testArgs) "Persistence regression"
            Assert-Trx "persistence.trx" 2
        }
    }
    Run-Stage "stressBuild" {
        Invoke-Dotnet (@("build",$stressProject,"-c","Release") + $buildProps) "Stress build"
    }
    Run-Stage "stress" {
        $dll = "GameServer/Tests/GS01CH/bin/Release/net8.0/Game.Server.GS01CH.Stress.dll"
        if (-not (Test-Path $dll)) { throw "Stress output not found: $dll" }
        $runArgs = @($dll,"--rounds","$Rounds","--warmup","$Warmup",
            "--requests","$Requests","--monsters","$Monsters","--sessions","$Sessions",
            "--journal-saves","$JournalSaves","--round-timeout-sec","$RoundTimeoutSeconds",
            "--out",$OutputDirectory)
        if ($MaxRetainedGrowthMiB -gt 0) {
            $runArgs += @("--max-retained-growth-mib", $MaxRetainedGrowthMiB.ToString([Globalization.CultureInfo]::InvariantCulture))
        }
        Invoke-Dotnet $runArgs "Concurrent memory stress"
        $summaryFile = Join-Path $OutputDirectory "summary.json"
        if (-not (Test-Path -LiteralPath $summaryFile)) { throw "Missing stress summary." }
        $summary = Get-Content -LiteralPath $summaryFile -Raw | ConvertFrom-Json
        if ($summary.Status -ne "Passed" -or $summary.MeasuredRounds -ne $Rounds) {
            throw "Stress summary is incomplete or failed."
        }
    }
    if ($DatabaseProbes) {
        Run-Stage "databaseProbes" {
            if ([string]::IsNullOrWhiteSpace($env:GS01CH_MYSQL) -or [string]::IsNullOrWhiteSpace($env:GS01CH_REDIS_HOST)) {
                throw "Set GS01CH_MYSQL and GS01CH_REDIS_HOST for isolated test services first."
            }
            Invoke-Dotnet (@("test",$coreProject,"--filter","FullyQualifiedName~GS01CHDatabaseProbeTests",
                "--logger","trx;LogFileName=database-probes.trx") + $testArgs) "Read-only DB probes"
            Assert-Trx "database-probes.trx" 2
        }
    } else { $status.Steps.databaseProbes = "Skipped" }
    $status.Status = "Passed"
    Write-Host "GS01CH completed. Results: $OutputDirectory"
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
