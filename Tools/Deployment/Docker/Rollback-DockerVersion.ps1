param([switch]$Apply)
$ErrorActionPreference='Stop'
& (Join-Path $PSScriptRoot 'Switch-DockerVersion.ps1') -Rollback -Apply:$Apply
