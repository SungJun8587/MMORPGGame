param(
    [Parameter(Mandatory=$true)][string]$Output,
    [ValidateSet('win-x64','linux-x64','linux-arm64')][string]$Runtime = 'win-x64',
    [switch]$SelfContained
)
$ErrorActionPreference = 'Stop'
$dest = [IO.Path]::GetFullPath($Output)
$parent = Split-Path -Parent $dest
if (!(Test-Path -LiteralPath $parent -PathType Container) -or (Test-Path -LiteralPath $dest)) { throw 'Output parent must exist and output must not exist.' }
$stage = Join-Path $parent ('.all-servers-' + [Guid]::NewGuid().ToString('N'))
try {
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    foreach ($role in @('AccountServer','GatewayServer','ZoneServer','PatchServer')) {
        & (Join-Path $PSScriptRoot 'Publish-GameServer.ps1') -Role $role -Output (Join-Path $stage $role) -Runtime $Runtime -SelfContained:$SelfContained
    }
    [IO.Directory]::Move($stage, $dest)
    Write-Host "Published all binary packages: $dest"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
