[CmdletBinding()]
param([string]$ConfigDir,[switch]$Apply,[switch]$Offline,[switch]$ExistingUsers,[switch]$ResumeCompleted,[string]$UserHost='localhost')
if($ResumeCompleted -and (!$Apply -or !$Offline)){throw 'ResumeCompleted requires -Apply -Offline.'}
$mode=if($Apply){'Initialize'}else{'Plan'}
& (Join-Path $PSScriptRoot 'Invoke-DatabaseProvisioning.ps1') -Mode $mode -ConfigDir $ConfigDir -Apply:$Apply -Offline:$Offline -ExistingUsers:$ExistingUsers -ResumeCompleted:$ResumeCompleted -UserHost $UserHost
exit $LASTEXITCODE
