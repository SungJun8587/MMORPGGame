[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [switch]$NoRestore,
    [switch]$Publish,
    [string]$PublishDirectory,
    [string]$RepositoryRoot = '',
    [switch]$BinLog
)
$ErrorActionPreference = 'Stop'
# Support both GameTool callers passing -RepositoryRoot and legacy BAT callers.
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Join-Path $PSScriptRoot '../../../..'
}
$root = [IO.Path]::GetFullPath($RepositoryRoot)
if (!(Test-Path -LiteralPath $root -PathType Container)) { throw "Missing repository: $root" }
$project = Join-Path $root 'GameViewer\App\GameViewer.App.csproj'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw "Missing project: $project" }
$verb = if ($Publish) { 'publish' } else { 'build' }
$arguments = @($verb, $project, '-c', $Configuration, '--nologo')
if ($NoRestore) { $arguments += '--no-restore' }
if ($PublishDirectory) {
    if (!$Publish) { throw 'PublishDirectory requires -Publish' }
    $arguments += @('-o', $PublishDirectory)
}
if ($BinLog) {
    $logs = Join-Path $root 'GameViewer\App\obj\BuildLogs'
    $cfg = Join-Path $root 'GameTool/Config/GameTool.json'
    if (Test-Path -LiteralPath $cfg) {
        $logging = (Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).Logging
        if ($logging.Enabled -eq $false -or $logging.FileEnabled -eq $false) { throw 'GameTool file logging disabled; remove -BinLog or enable logging.' }
        if ($logging.Directory) {
            $base = [Environment]::ExpandEnvironmentVariables([string]$logging.Directory)
            if (-not [IO.Path]::IsPathRooted($base)) { $base = Join-Path (Join-Path $root "GameTool/Bin/$Configuration") $base }
            $logs = Join-Path $base 'Build/GameViewer'
        }
    }
    New-Item -ItemType Directory -Force -Path $logs | Out-Null
    $arguments += "-bl:$logs\$verb-$Configuration-$([Guid]::NewGuid()).binlog"
}
$timer = [Diagnostics.Stopwatch]::StartNew()
& dotnet @arguments
$code = $LASTEXITCODE
$timer.Stop()
Write-Host ("Client {0}: {1:N2}s (exit {2})" -f $verb, $timer.Elapsed.TotalSeconds, $code)
exit $code
