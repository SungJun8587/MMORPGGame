[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$JournalPath,
    [switch]$OfflineConfirmed,
    [switch]$CompareDb,
    [string]$ReportPath = "",
    [ValidateRange(2,1024)][int]$MaxMiB = 64,
    [ValidateRange(1,1000000)][int]$MaxFrames = 500000,
    [ValidateRange(1,20000)][int]$MaxEntries = 1000,
    [ValidateRange(1,1800)][int]$TimeoutSeconds = 120
)
$ErrorActionPreference = "Stop"
if (-not $OfflineConfirmed) {
    throw "Stop all journal writers or use a consistent offline copy, then pass -OfflineConfirmed."
}
if ($CompareDb -and [string]::IsNullOrWhiteSpace($env:GS01DC_MYSQL_READONLY)) {
    throw "Set GS01DC_MYSQL_READONLY to a SELECT-only database connection."
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "Install the .NET 8 SDK."
}
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
# Resolve user-supplied paths before changing the working directory.
$journal = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($JournalPath)
$report = ""
if (-not [string]::IsNullOrWhiteSpace($ReportPath)) {
    $report = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportPath)
}
Push-Location $root
try {
    $project = "GameServer/Tools/JournalDoctor/Game.JournalDoctor.csproj"
    & dotnet build $project -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
    if ($LASTEXITCODE -ne 0) { throw "JournalDoctor build failed." }
    $dll = "GameServer/Tools/JournalDoctor/bin/Release/net8.0/Game.JournalDoctor.dll"
    if (-not (Test-Path -LiteralPath $dll)) { throw "JournalDoctor output not found: $dll" }
    $runArgs = @($dll,"--offline","--journal",$journal,"--max-mib","$MaxMiB",
        "--max-frames","$MaxFrames","--max-entries","$MaxEntries","--timeout-sec","$TimeoutSeconds")
    if ($CompareDb) { $runArgs += "--compare-db" }
    if ($report) { $runArgs += @("--report",$report) }
    & dotnet @runArgs
    $result = $LASTEXITCODE
    exit $result
} finally { Pop-Location }
