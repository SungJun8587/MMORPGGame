[CmdletBinding()]
param([string]$ConfigDir,[switch]$Apply,[switch]$Offline)
$mode=if($Apply){'Update'}else{'Plan'}
& (Join-Path $PSScriptRoot 'Invoke-DatabaseProvisioning.ps1') -Mode $mode -ConfigDir $ConfigDir -Apply:$Apply -Offline:$Offline
exit $LASTEXITCODE
