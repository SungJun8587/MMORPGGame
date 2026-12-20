[CmdletBinding()]
param(
    [ValidateRange(1,10)][int]$Rounds = 1,
    [string]$OutputDirectory = "",
    [switch]$MySql
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $suffix = [Guid]::NewGuid().ToString("N").Substring(0,8)
    $OutputDirectory = Join-Path $root "Logs/GS01DE/$stamp-$suffix"
}
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw "Use a new output directory." }
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$statusPath = Join-Path $OutputDirectory "run-status.json"
$status = [ordered]@{
    Status = "Running"
    Started = (Get-Date).ToString("o")
    Rounds = $Rounds
    Steps = [ordered]@{ concurrency="NotRun"; crashBuild="NotRun"; crash="NotRun"; mysql="NotRun" }
}
function Save-Status { $status | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $statusPath -Encoding UTF8 }
function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet returned $LASTEXITCODE. Check test reports/console." }
}
function Assert-Trx([string]$Name, [int]$Minimum) {
    $file = Join-Path $OutputDirectory $Name
    if (-not (Test-Path -LiteralPath $file)) { throw "Missing test report: $Name" }
    [xml]$trx = Get-Content -LiteralPath $file -Raw
    $counts = $trx.SelectSingleNode("//*[local-name()='Counters']")
    if ($null -eq $counts -or [int]$counts.GetAttribute("executed") -lt $Minimum -or
        [int]$counts.GetAttribute("passed") -lt $Minimum -or [int]$counts.GetAttribute("failed") -ne 0) {
        throw "Test report failed or contained too few passing cases: $Name"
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
    } finally { Save-Status }
}

Save-Status
Push-Location $root
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "Install the .NET 8 SDK first." }
    $props = @("-p:SkipXlsxGeneration=true", "-p:CoreIsolatedOutput=true")
    $unitProject = "GameServer/Tests/GS01CG/Game.Persistence.GS01CG.Tests.csproj"
    $crashProject = "GameServer/Tests/GS01DE/Game.Server.GS01DE.CrashHarness.csproj"
    $dbProject = "GameServer/Tests/GS01DA/Game.Persistence.GS01DA.MySql.Tests.csproj"
    $testArgs = @("-c","Release","--results-directory",$OutputDirectory,
        "--blame-hang-timeout","4m","--blame-hang-dump-type","none") + $props

    Run-Stage "concurrency" {
        Invoke-Dotnet (@("test",$unitProject,"--filter","FullyQualifiedName~GS01DEJournalConcurrencyTests",
            "--logger","trx;LogFileName=concurrency.trx") + $testArgs)
        Assert-Trx "concurrency.trx" 9
    }
    Run-Stage "crashBuild" {
        Invoke-Dotnet (@("build",$crashProject,"-c","Release") + $props)
    }
    Run-Stage "crash" {
        $dll = "GameServer/Tests/GS01DE/bin/Release/net8.0/Game.Server.GS01DE.CrashHarness.dll"
        if (-not (Test-Path -LiteralPath $dll)) { throw "Crash harness output not found." }
        $reportPath = Join-Path $OutputDirectory "crash-report.json"
        Invoke-Dotnet @($dll,"--rounds","$Rounds","--report",$reportPath)
        $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
        if ($report.Status -ne "Passed" -or $report.ExpectedCases -ne (7 * $Rounds) -or
            $report.PassedCases -ne (7 * $Rounds) -or $report.Cases.Count -ne (7 * $Rounds)) {
            throw "Crash harness report incomplete or failed."
        }
    }
    if ($MySql) {
        Run-Stage "mysql" {
            if ([string]::IsNullOrWhiteSpace($env:GS01DA_MYSQL)) {
                throw "Set GS01DA_MYSQL to a disposable gs01da_test database. Do not use production."
            }
            Invoke-Dotnet (@("test",$dbProject,"--filter","FullyQualifiedName~GS01DEMySqlConcurrencyTests",
                "--logger","trx;LogFileName=mysql.trx") + $testArgs)
            Assert-Trx "mysql.trx" 4
        }
    } else {
        $status.Steps.mysql = "Skipped"
    }
    $status.Status = "Passed"
    Write-Host "GS01DE completed. Results: $OutputDirectory"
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
