[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [switch]$NoRestore,
    [switch]$Publish,
    [string]$PublishDirectory,
    [switch]$BinLog
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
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
    New-Item -ItemType Directory -Force -Path $logs | Out-Null
    $arguments += "-bl:$logs\$verb-$Configuration-$([Guid]::NewGuid()).binlog"
}
$timer = [Diagnostics.Stopwatch]::StartNew()
& dotnet @arguments
$code = $LASTEXITCODE
$timer.Stop()
Write-Host ("Client {0}: {1:N2}s (exit {2})" -f $verb, $timer.Elapsed.TotalSeconds, $code)
exit $code
