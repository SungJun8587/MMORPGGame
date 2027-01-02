param([Parameter(Mandatory=$true)][string]$Version,[switch]$Apply)
$ErrorActionPreference='Stop'
& (Join-Path $PSScriptRoot 'Switch-DockerVersion.ps1') -Version $Version -Apply:$Apply
