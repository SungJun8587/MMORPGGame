[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration='Debug', [ValidateRange(2,20)][int]$Runs=3, [switch]$NoRestore, [switch]$Detailed, [ValidateRange(0,64)][int]$MaxCpuCount=0, [string]$RepositoryRoot='')
$ErrorActionPreference='Stop'
# GT10: resolve the repository root from the relocated script, not its previous Tools directory.
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../..'))
} else {
    $root = [IO.Path]::GetFullPath($RepositoryRoot)
}
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameViewer/App/GameViewer.App.csproj') -PathType Leaf)) { throw 'Invalid repository root.' }
$project=Join-Path $root 'GameViewer\App\GameViewer.App.csproj'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw "Missing project: $project" }
$logs=Join-Path $root ('GameViewer\App\obj\BuildLogs\'+[Guid]::NewGuid())
$cfg = Join-Path $root 'GameTool/Config/GameTool.json'
if (Test-Path -LiteralPath $cfg) {
    $logging = (Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).Logging
    if ($logging.Enabled -eq $false -or $logging.FileEnabled -eq $false) { throw 'Build timing requires file logging; enable it explicitly.' }
    if ($logging.Directory) {
        $base = [Environment]::ExpandEnvironmentVariables([string]$logging.Directory)
        if (-not [IO.Path]::IsPathRooted($base)) { $base = Join-Path (Join-Path $root "GameTool/Bin/$Configuration") $base }
        $logs = Join-Path (Join-Path $base 'Build/GameViewer') ([Guid]::NewGuid().ToString('N'))
    }
}
New-Item -ItemType Directory -Path $logs -Force | Out-Null
$results=@()
for ($i=1; $i -le $Runs; $i++) {
    $argsList=@('build',$project,'-c',$Configuration,'--nologo',"-bl:$logs\run-$i.binlog")
    if ($MaxCpuCount -gt 0) { $argsList += "-m:$MaxCpuCount" }
    if ($Detailed) {
        $argsList += @('-fl', '-clp:PerformanceSummary', "-flp:logfile=$logs\run-$i.performance.log;verbosity=normal;PerformanceSummary")
    }
    if ($NoRestore) { $argsList+='--no-restore' }
    $timer=[Diagnostics.Stopwatch]::StartNew()
    & dotnet @argsList
    $code=$LASTEXITCODE
    $timer.Stop()
    $results += [pscustomobject]@{Run=$i;Seconds=[Math]::Round($timer.Elapsed.TotalSeconds,3);ExitCode=$code;Configuration=$Configuration;MaxCpuCount=$MaxCpuCount;Detailed=[bool]$Detailed}
    $results | Export-Csv -LiteralPath (Join-Path $logs 'timings.csv') -NoTypeInformation -Encoding UTF8
    if ($code -ne 0) { exit $code }
}
$results | Format-Table -AutoSize
Write-Host "Logs: $logs"
