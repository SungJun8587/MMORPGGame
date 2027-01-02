param(
    [string]$ProjectRoot = '',
    [string]$Configuration = 'Release',
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ProjectRoot)) {
    $ProjectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
}
$ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
if ($Configuration -notin @('Debug', 'Release')) { throw 'Configuration must be Debug or Release.' }
$project = Join-Path $ProjectRoot 'GameTool.csproj'
if (-not (Test-Path -LiteralPath $project)) { throw "Missing GameTool.csproj: $project" }
$required = @(
    'Services\BatchedExecutionOutput.cs',
    'Services\BoundedExecutionOutput.cs',
    'App\BuildPerformanceDialog.cs',
    'App\LogThroughputBenchmarkDialog.cs',
    'App\LogBenchmarkCsvValidation.cs',
    'App\LogBenchmarkComparisonDialog.cs',
    'App\LogBenchmarkStatisticsDialog.cs',
    'App\LogBenchmarkRegressionDialog.cs'
)
$issues = New-Object 'System.Collections.Generic.List[string]'
foreach ($rel in $required) {
    $path = Join-Path $ProjectRoot $rel
    if (-not (Test-Path -LiteralPath $path)) { $issues.Add("Missing: $rel"); continue }
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 3 -or $bytes[0] -ne 239 -or $bytes[1] -ne 187 -or $bytes[2] -ne 191) {
        $issues.Add("UTF-8 BOM missing: $rel")
    }
}
$references = @{
    'App\BuildPerformanceDialog.cs' = @('LogThroughputBenchmarkDialog', 'BatchedExecutionOutput')
    'App\LogThroughputBenchmarkDialog.cs' = @('LogBenchmarkComparisonDialog', 'LogBenchmarkStatisticsDialog', 'LogBenchmarkRegressionDialog')
    'App\LogBenchmarkComparisonDialog.cs' = @('LogBenchmarkCsvValidation.Validate')
    'App\LogBenchmarkStatisticsDialog.cs' = @('LogBenchmarkCsvValidation.Validate')
    'App\LogBenchmarkRegressionDialog.cs' = @('LogBenchmarkCsvValidation.Validate')
}
foreach ($rel in $references.Keys) {
    $path = Join-Path $ProjectRoot $rel
    if (-not (Test-Path -LiteralPath $path)) { continue }
    $body = [System.IO.File]::ReadAllText($path)
    foreach ($symbol in $references[$rel]) {
        if (-not $body.Contains($symbol)) { $issues.Add("Missing reference '$symbol': $rel") }
    }
}
if ($issues.Count -gt 0) {
    $issues | ForEach-Object { Write-Host "[FAIL] $_" -ForegroundColor Red }
    exit 1
}
Write-Host '[PASS] GameTool source presence, BOM and expected references.' -ForegroundColor Green
if ($SkipBuild) { Write-Host 'Build skipped by request.'; exit 0 }
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    Write-Host '[FAIL] dotnet SDK not found. Install .NET 8 SDK and retry.' -ForegroundColor Red
    exit 2
}
$logDir = Join-Path $ProjectRoot 'BuildLogs'
$configPath = Join-Path $ProjectRoot 'Config/GameTool.json'
if (Test-Path -LiteralPath $configPath) {
    $logging = (Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json).Logging
    if ($logging.Enabled -eq $false -or $logging.FileEnabled -eq $false) {
        & dotnet build $project --configuration $Configuration --nologo -v minimal
        exit $LASTEXITCODE
    }
    if ($logging.Directory) {
        $base = [Environment]::ExpandEnvironmentVariables([string]$logging.Directory)
        if (-not [IO.Path]::IsPathRooted($base)) { $base = Join-Path (Join-Path $ProjectRoot "Bin/$Configuration") $base }
        $logDir = Join-Path $base 'Build'
    }
}
[System.IO.Directory]::CreateDirectory($logDir) | Out-Null
$logFile = Join-Path $logDir ('GameTool_build-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fffffff') + '-' + $PID + '.log')
Write-Host "Building $project ($Configuration). Log: $logFile"
# Avoid pipelines masking dotnet exit code. Capture stdout/stderr together.
& dotnet build $project --configuration $Configuration --nologo -v minimal *> $logFile
$exitCode = $LASTEXITCODE
Get-Content -LiteralPath $logFile -Tail 40 | ForEach-Object { Write-Host $_ }
if ($exitCode -ne 0) {
    Write-Host "[FAIL] dotnet build exited with code $exitCode" -ForegroundColor Red
    exit $exitCode
}
Write-Host '[PASS] dotnet build succeeded.' -ForegroundColor Green
exit 0
