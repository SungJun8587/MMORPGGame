# Cooperative stop, not a force-kill. Only accepts a planner-created per-config marker.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Config)
$ErrorActionPreference='Stop'
$config=(Resolve-Path -LiteralPath $Config).Path
$settings=Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
if(!$settings.StopFile){throw 'Configuration does not specify a stop marker; use Ctrl+C.'}
$expected=Join-Path (Join-Path (Split-Path -Parent $config) 'RunState') (([IO.Path]::GetFileNameWithoutExtension($config))+'.stop')
if(![IO.Path]::GetFullPath($settings.StopFile).Equals([IO.Path]::GetFullPath($expected),[StringComparison]::OrdinalIgnoreCase)){throw 'Stop marker does not match this configuration.'}
$parent=Split-Path -Parent $expected
foreach($path in @($parent,(Split-Path -Parent $parent))){
    $item=Get-Item -LiteralPath $path -Force
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Linked stop directory not allowed.'}
}
if(!(Test-Path -LiteralPath $expected)){
    $stream=[IO.File]::Open($expected,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    $stream.Dispose()
}
Write-Host 'Stop requested. Verify process exit before removing the marker or deploying.'
