param(
    [string]$RepositoryRoot = '',
    [Parameter(Mandatory=$true)][ValidateSet('AccountServer','GatewayServer','ZoneServer','PatchServer','LogServer')][string]$Role,
    [Parameter(Mandatory=$true)][string]$Output,
    [ValidateSet('win-x64','linux-x64','linux-arm64')][string]$Runtime = 'win-x64',
    [switch]$SelfContained
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..'))
} else { $root = [IO.Path]::GetFullPath($RepositoryRoot) }
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameTool/GameTool.csproj') -PathType Leaf)) { throw 'Invalid repository root.' }
$dest = [IO.Path]::GetFullPath($Output)
$parent = Split-Path -Parent $dest
$repoPrefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if ($dest.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or $dest.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Output must be outside repository.' }
if (!(Test-Path -LiteralPath $parent -PathType Container) -or (Test-Path -LiteralPath $dest)) { throw 'Output parent must exist and output must not exist.' }
$stage = Join-Path $parent ('.server-publish-' + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $root "GameServer/$Role/Game.$Role.csproj"
$sc = if ($SelfContained) { 'true' } else { 'false' }
try {
    & dotnet publish $project -c Release -r $Runtime --self-contained $sc -o $stage '-p:SkipMySql=false' '-p:PublishSingleFile=false' '-p:PublishTrimmed=false'
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    # Known project configuration is deliberately not shipped. Provision separately.
    Get-ChildItem -LiteralPath $stage -File -Force | Where-Object { $_.Name -like 'appsettings*.json' -or $_.Name -like '*.Features.json' } | Remove-Item -Force
    & python (Join-Path $root 'GameTool/Scripts/Client/Deployment/Patch/Verify-ServerPackage.py') --root $stage --role $Role --rid $Runtime
    if ($LASTEXITCODE -ne 0) { throw 'Package verification failed' }
    [IO.Directory]::Move($stage, $dest)
    Write-Host "Published binary-only package: $dest"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
