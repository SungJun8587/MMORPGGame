[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Config,
    [Parameter(Mandatory=$true)][string]$RelativePath,
    [string]$QuarantineRoot,
    [ValidatePattern('^[0-9A-F]{64}$')][string]$Apply,
    [switch]$Offline
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$dll=Join-Path $root 'DatabaseMigrator/Bin/Release/DatabaseMigrator.dll'
if(!(Test-Path -LiteralPath $dll -PathType Leaf)){throw 'Build DatabaseMigrator Release first.'}
if(([bool]$Apply) -ne ([bool]$Offline)){throw 'Apply requires the preview token and -Offline together.'}
$mode=if($QuarantineRoot){'--recover-quarantine'}else{'--recover-logdb'}
$argvList=@($dll,$mode,(Resolve-Path -LiteralPath $Config).Path,$RelativePath)
if($QuarantineRoot){$argvList+=(Resolve-Path -LiteralPath $QuarantineRoot).Path}
if($Apply){$argvList+=@('--apply',$Apply,'--offline')}
$argvList+=@('--server-root',(Join-Path $root 'GameServer'))
& dotnet @argvList
exit $LASTEXITCODE
