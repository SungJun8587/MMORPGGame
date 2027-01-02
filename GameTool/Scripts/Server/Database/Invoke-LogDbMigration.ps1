[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Create','Provision','Validate','PrepareNumeric','CheckNumeric','ExtendNumeric','PlanCoverage','EnsureCoverage','InspectNumeric','PlanLegacy','InspectLegacy','IndexLegacy','PrepareLegacy','ActivateLegacy','ExtendLegacy')][string]$Mode,
    [Parameter(Mandatory=$true)][string]$LogConfig,
    [string]$StartDate,[string]$EndDate,
    [ValidateRange(1,365)][int]$DailyAhead=14,[ValidateRange(1,24)][int]$MonthlyAhead=3,
    [switch]$Apply,[switch]$Offline
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$dll=Join-Path $root 'DatabaseMigrator/Bin/Release/DatabaseMigrator.dll'
if(!(Test-Path -LiteralPath $dll -PathType Leaf)){throw 'Build DatabaseMigrator Release first.'}
$config=(Resolve-Path -LiteralPath $LogConfig).Path
$write=$Mode -in @('Create','Provision','PrepareNumeric','ExtendNumeric','EnsureCoverage','IndexLegacy','PrepareLegacy','ActivateLegacy','ExtendLegacy')
if($write -and (!$Apply -or !$Offline)){throw 'Stop all writers, back up, then supply -Apply -Offline.'}
if(!$write -and ($Apply -or $Offline) -and $Mode -ne 'CheckNumeric'){throw 'Read-only mode does not need -Apply/-Offline.'}
if($Mode -eq 'CheckNumeric' -and (!$Offline -or $Apply)){throw 'CheckNumeric requires -Offline only.'}
if($Mode -in @('PrepareNumeric','InspectNumeric','PlanLegacy','PrepareLegacy','ActivateLegacy')){
    if(!$StartDate -or !$EndDate){throw 'StartDate and EndDate required (yyyy-MM-dd).'}
}
if($Mode -in @('ExtendNumeric','ExtendLegacy') -and !$EndDate){throw 'EndDate required.'}
$command=switch($Mode){
    Create {@('--create-logdb',$config)}
    Provision {@('--provision-logdb',$config)}
    Validate {@('--validate-logdb',$config)}
    PrepareNumeric {@('--prepare-numeric-logdb',$config,$StartDate,$EndDate)}
    CheckNumeric {@('--check-numeric-logdb',$config,'--offline')}
    ExtendNumeric {@('--extend-numeric-logdb',$config,$EndDate)}
    PlanCoverage {@('--plan-numeric-coverage',$config,"$DailyAhead","$MonthlyAhead")}
    EnsureCoverage {@('--ensure-numeric-coverage',$config,"$DailyAhead","$MonthlyAhead")}
    InspectNumeric {@('--inspect-numeric-logdb',$config,$StartDate,$EndDate)}
    PlanLegacy {@('--maintain-logdb',$config,'plan',$StartDate,$EndDate)}
    InspectLegacy {@('--maintain-logdb',$config,'inspect')}
    IndexLegacy {@('--maintain-logdb',$config,'indexes')}
    PrepareLegacy {@('--maintain-logdb',$config,'prepare',$StartDate,$EndDate)}
    ActivateLegacy {@('--maintain-logdb',$config,'activate',$StartDate,$EndDate)}
    ExtendLegacy {@('--maintain-logdb',$config,'extend',$EndDate)}
}
if($write){$command+=@('--apply','--offline')}
$command+=@('--server-root',(Join-Path $root 'GameServer'))
& dotnet $dll @command
exit $LASTEXITCODE
