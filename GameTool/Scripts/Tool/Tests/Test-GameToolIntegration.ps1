param(
    [string]$ProjectRoot = ''
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ProjectRoot)) {
    $ProjectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
}
$ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
$project = Join-Path $ProjectRoot 'GameTool.csproj'
if (-not (Test-Path -LiteralPath $project)) { throw "GameTool.csproj not found: $project" }
$required = @(
    'Services\BatchedExecutionOutput.cs',
    'Services\BoundedExecutionOutput.cs',
    'App\LogThroughputBenchmarkDialog.cs',
    'App\LogBenchmarkCsvValidation.cs',
    'App\LogBenchmarkComparisonDialog.cs',
    'App\LogBenchmarkStatisticsDialog.cs',
    'App\LogBenchmarkRegressionDialog.cs',
    'App\BuildPerformanceDialog.cs'
)
$errors = New-Object System.Collections.Generic.List[string]
foreach ($rel in $required) {
    $path = Join-Path $ProjectRoot $rel
    if (-not (Test-Path -LiteralPath $path)) {
        $errors.Add("Missing: $rel")
        continue
    }
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 3 -or $bytes[0] -ne 239 -or $bytes[1] -ne 187 -or $bytes[2] -ne 191) {
        $errors.Add("Not UTF-8 BOM: $rel")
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
    foreach ($name in $references[$rel]) {
        if (-not $body.Contains($name)) { $errors.Add("Missing reference $name in $rel") }
    }
}
Write-Host "GameTool integration audit: $($required.Count) required files checked."
if ($errors.Count -gt 0) {
    $errors | ForEach-Object { Write-Host "[FAIL] $_" -ForegroundColor Red }
    exit 1
}
Write-Host '[PASS] File presence, UTF-8 BOM, and expected class references.' -ForegroundColor Green
Write-Host 'Note: This is a static audit, not a dotnet build or runtime test.'
exit 0
