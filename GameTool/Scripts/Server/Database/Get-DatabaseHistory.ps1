[CmdletBinding()]
param([string]$ConfigDir)
& (Join-Path $PSScriptRoot 'Invoke-DatabaseProvisioning.ps1') -Mode History -ConfigDir $ConfigDir
exit $LASTEXITCODE
