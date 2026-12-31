[CmdletBinding()]
param([string]$ConfigDir)
& (Join-Path $PSScriptRoot 'Invoke-DatabaseProvisioning.ps1') -Mode Status -ConfigDir $ConfigDir
exit $LASTEXITCODE
