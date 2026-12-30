[CmdletBinding()]
param([string]$ConfigDir,[switch]$Audit,[string]$SourceDatabase)
$mode=if($Audit){'Audit'}else{'Validate'}
& (Join-Path $PSScriptRoot 'Invoke-DatabaseProvisioning.ps1') -Mode $mode -ConfigDir $ConfigDir -SourceDatabase $SourceDatabase
exit $LASTEXITCODE
