param(
    [Parameter(Mandatory=$true)][ValidateSet('AccountServer','GatewayServer','ZoneServer','PatchServer')][string]$Role,
    [Parameter(Mandatory=$true)][string]$Output,
    [ValidateSet('win-x64','linux-x64','linux-arm64')][string]$Runtime = 'win-x64',
    [switch]$SelfContained
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dest = [IO.Path]::GetFullPath($Output)
$parent = Split-Path -Parent $dest
if (!(Test-Path -LiteralPath $parent -PathType Container) -or (Test-Path -LiteralPath $dest)) { throw 'Output parent must exist and output must not exist.' }
$stage = Join-Path $parent ('.server-publish-' + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $root "GameServer/$Role/Game.$Role.csproj"
$sc = if ($SelfContained) { 'true' } else { 'false' }
try {
    & dotnet publish $project -c Release -r $Runtime --self-contained $sc -o $stage '-p:SkipMySql=false' '-p:PublishSingleFile=false' '-p:PublishTrimmed=false'
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    # Known project configuration is deliberately not shipped. Provision separately.
    Get-ChildItem -LiteralPath $stage -File -Force | Where-Object { $_.Name -like 'appsettings*.json' -or $_.Name -like '*.Features.json' } | Remove-Item -Force
    & python (Join-Path $root 'GameTool/Scripts/Deployment/Patch/Verify-ServerPackage.py') --root $stage --role $Role --rid $Runtime
    if ($LASTEXITCODE -ne 0) { throw 'Package verification failed' }
    [IO.Directory]::Move($stage, $dest)
    Write-Host "Published binary-only package: $dest"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
