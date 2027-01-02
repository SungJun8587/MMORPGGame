param(
    [Parameter(Mandatory=$true)][string]$Output,
    [ValidateSet('win-x64','linux-x64','linux-arm64')][string]$Runtime = 'win-x64',
    [switch]$SelfContained,
    [switch]$IncludeLogServer
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../..'))
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameTool/GameTool.csproj') -PathType Leaf)) { throw 'Invalid repository root.' }
$dest = [IO.Path]::GetFullPath($Output)
$parent = Split-Path -Parent $dest
$repoPrefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if ($dest.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or $dest.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Output must be outside repository.' }
if (!(Test-Path -LiteralPath $parent -PathType Container) -or (Test-Path -LiteralPath $dest)) { throw 'Output parent must exist and output must not exist.' }
$stage = Join-Path $parent ('.all-servers-' + [Guid]::NewGuid().ToString('N'))
try {
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    $roles=@('AccountServer','GatewayServer','ZoneServer','PatchServer')
    if($IncludeLogServer){$roles+='LogServer'}
    foreach ($role in $roles) {
        & (Join-Path $PSScriptRoot 'Publish-GameServer.ps1') -RepositoryRoot $root -Role $role -Output (Join-Path $stage $role) -Runtime $Runtime -SelfContained:$SelfContained
        if (-not $?) { throw "Server publish failed: $role" }
    }
    # Shared runtime configuration lives beside the role directories, not inside their binary folders.
    # The destination must be new: never overwrite an existing production Config.
    $configSource = Join-Path $root 'GameServer/Config'
    if (-not (Test-Path -LiteralPath $configSource -PathType Container)) { throw "Server Config directory missing: $configSource" }
    $configTarget = Join-Path $stage 'Config'
    Copy-Item -LiteralPath $configSource -Destination $configTarget -Recurse -Force
    $required = @('gatewayserver_account_config.json', 'zoneserver_config.json')
    foreach ($name in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $configTarget $name) -PathType Leaf)) { throw "Required server config missing: $name" }
    }
    Write-Warning 'Config may contain secrets. Review and secure the deployed Config before production use.'
    [IO.Directory]::Move($stage, $dest)
    Write-Host "Published all binary packages: $dest"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
