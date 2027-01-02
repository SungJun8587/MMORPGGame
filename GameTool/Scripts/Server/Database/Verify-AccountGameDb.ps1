[CmdletBinding()]
param([string]$ConfigDir,[switch]$Check)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$project = Join-Path $root 'GameTest/SplitStoreSmoke/SplitStoreSmoke.csproj'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw 'SplitStoreSmoke project missing.' }
& dotnet run --project $project -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($Check) {
    # Run in a child process because the shared bridge uses exit.
    $bridge = Join-Path $PSScriptRoot 'Invoke-DatabaseManager.ps1'
    $cli = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$bridge,'-Mode','Validate','-Scope','Data')
    if ($ConfigDir) { $cli += @('-ConfigDir',$ConfigDir) }
    & powershell.exe @cli
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host '[PASS] Live database schema/history validation (read-only).'
} else {
    Write-Host '[INFO] Live database validation skipped. Use -Check to enable.'
}
exit 0
