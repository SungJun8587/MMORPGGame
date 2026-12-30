param(
    [Parameter(Mandatory=$true)][string]$Output,
    [Parameter(Mandatory=$true)][string]$PatchUrl,
    [Parameter(Mandatory=$true)][string]$PublicKey,
    [ValidateSet('Development','Production')][string]$Mode = 'Production'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path
# One launcher BAT source for both source checkout and distribution.
$launcherBat = Join-Path $root 'Start-Client-Launcher.bat'
if (!(Test-Path -LiteralPath $launcherBat -PathType Leaf)) { throw 'Missing root Start-Client-Launcher.bat.' }
$dest = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $dest) { throw 'Output must not exist.' }
$uri = [Uri]$PatchUrl
if (!$uri.IsAbsoluteUri -or ($uri.Scheme -ne 'https' -and !($Mode -eq 'Development' -and $uri.Scheme -eq 'http' -and $uri.IsLoopback)) -or $uri.UserInfo -or $uri.Query -or $uri.Fragment) { throw 'Invalid patch URL.' }
$key = Get-Item -LiteralPath $PublicKey
if ($key.PSIsContainer -or $key.Length -gt 16384) { throw 'Invalid public key.' }
$pem = [IO.File]::ReadAllText($key.FullName).Trim()
if ($pem -notmatch '\A-----BEGIN PUBLIC KEY-----\r?\n[A-Za-z0-9+/=\r\n]+-----END PUBLIC KEY-----\z') { throw 'Only a public SPKI PEM is accepted.' }
# OpenSSL validates and canonicalizes the public key; never copy the input file verbatim.
$parent = Split-Path -Parent $dest
if (!(Test-Path -LiteralPath $parent -PathType Container)) { throw 'Output parent must exist.' }
$work = Join-Path $parent ('.launcher-publish-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $game = Join-Path $work 'game'
    $launcher = Join-Path $work 'launcher'
    & (Join-Path $PSScriptRoot 'Publish-GameViewer.ps1') -Output $game -RepositoryRoot $root
    if (-not $?) { throw 'GameViewer publish failed.' }
    & dotnet publish (Join-Path $root 'GameViewer/Launcher/GameViewer.Launcher.csproj') -c Release -o $launcher
    if ($LASTEXITCODE -ne 0) { throw 'Launcher publish failed.' }
    foreach ($f in Get-ChildItem -LiteralPath $launcher -Force) {
        if (Test-Path -LiteralPath (Join-Path $game $f.Name)) { throw "Publish collision: $($f.Name)" }
        Copy-Item -LiteralPath $f.FullName -Destination $game -Recurse
    }
    $updater = Join-Path $game 'Updater'
    if (Test-Path -LiteralPath $updater) { throw 'Updater collision.' }
    & dotnet publish (Join-Path $root 'GameViewer/Updater/GameViewer.Updater.csproj') -c Release -o $updater
    if ($LASTEXITCODE -ne 0) { throw 'Updater publish failed.' }
    $security = Join-Path $game 'Security'
    New-Item -ItemType Directory -Path $security | Out-Null
    $pub = Join-Path $security 'patch-public.pem'
    & openssl rsa -pubin -in $key.FullName -pubout -out $pub
    if ($LASTEXITCODE -ne 0) { throw 'RSA public key validation failed.' }
    $info = & openssl rsa -pubin -in $pub -text -noout
    if ($LASTEXITCODE -ne 0 -or ($info -join "`n") -notmatch 'Public-Key: \((\d+) bit\)' -or [int]$Matches[1] -lt 2048) { throw 'RSA key must be at least 2048 bits.' }
    $settings = @{schemaVersion=1; patchUrl=$uri.AbsoluteUri; publicKey='Security/patch-public.pem'} | ConvertTo-Json
    [IO.File]::WriteAllText((Join-Path $game 'LauncherSettings.json'), $settings, (New-Object System.Text.UTF8Encoding($false)))
    $launcherBatOutput = Join-Path $game 'Start-Client-Launcher.bat'
    if (Test-Path -LiteralPath $launcherBatOutput) { throw 'Launcher BAT publish collision.' }
    if (Test-Path -LiteralPath (Join-Path $game 'Start-GameViewerLauncher.bat')) { throw 'Unexpected legacy launcher BAT in package.' }
    Copy-Item -LiteralPath $launcherBat -Destination $launcherBatOutput
    if ((Get-FileHash -LiteralPath $launcherBatOutput -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $launcherBat -Algorithm SHA256).Hash) {
        throw 'Launcher BAT copy checksum mismatch.'
    }
    foreach ($name in @('GameViewer.App.exe','GameViewer.Launcher.exe','Updater/GameViewer.Updater.exe','Security/patch-public.pem','LauncherSettings.json','Start-Client-Launcher.bat')) {
        if (!(Test-Path -LiteralPath (Join-Path $game $name) -PathType Leaf)) { throw "Missing: $name" }
    }
    & python (Join-Path $root 'GameTool/Scripts/Client/Deployment/Patch/Verify-LauncherPackage.py') $game
    if ($LASTEXITCODE -ne 0) { throw 'Package audit failed.' }
    [IO.Directory]::Move($game, $dest)
    Write-Host "Published launcher package: $dest"
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
