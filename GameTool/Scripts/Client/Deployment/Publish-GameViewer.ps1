[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Output, [string]$RepositoryRoot = '')
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../..'))
} else {
    $root = [IO.Path]::GetFullPath($RepositoryRoot)
}
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameViewer/App/GameViewer.App.csproj') -PathType Leaf)) { throw 'Invalid repository root.' }
$dest = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $dest) { throw "Output must not exist: $dest" }
& dotnet publish (Join-Path $root 'GameViewer/App/GameViewer.App.csproj') -c Release -o $dest
if ($LASTEXITCODE -ne 0) { throw 'Publish failed; discard the incomplete output.' }
foreach ($file in @('GameViewer.App.exe','Config/GameViewer.json','Config/EngineSettings.json','GameData/Hero.json','Assets/Maps/Atlas.json','Assets/Maps/zone1.height.json','GameData/Maps/zone1.map.json')) {
    if (!(Test-Path -LiteralPath (Join-Path $dest $file) -PathType Leaf)) { throw "Missing publish file: $file" }
}
$expected = Join-Path ([IO.Path]::GetTempPath()) ("mmorpg-public-" + [Guid]::NewGuid().ToString('N'))
try {
    & python (Join-Path $root 'GameTool/Scripts/Client/Data/Export/Export-ClientData.py') --source (Join-Path $root 'GameData') --output $expected
    if ($LASTEXITCODE -ne 0) { throw 'Public data verification failed.' }
    $actual = Join-Path $dest 'GameData'
    & python (Join-Path $root 'GameTool/Scripts/Client/Data/Manifest/manage_game_data_manifest.py') verify --root $actual --scope client
    if ($LASTEXITCODE -ne 0) { throw 'Published manifest verification failed.' }
    $files = @(Get-ChildItem -LiteralPath $expected -Recurse -File)
    if (@(Get-ChildItem -LiteralPath $actual -Recurse -File).Count -ne $files.Count) { throw 'Unexpected published GameData files.' }
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($expected.Length + 1)
        $target = Join-Path $actual $rel
        if (!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $f.FullName).Hash) { throw "Public data mismatch: $rel" }
    }
} finally {
    if (Test-Path -LiteralPath $expected) { Remove-Item -LiteralPath $expected -Recurse -Force }
}
$assets = Join-Path $dest 'Assets'
& python (Join-Path $root 'GameTool/Scripts/Client/Data/Manifest/manage_asset_manifest.py') generate --root $assets
if ($LASTEXITCODE -ne 0) { throw 'Asset manifest generation failed; discard output.' }
& python (Join-Path $root 'GameTool/Scripts/Client/Data/Manifest/manage_asset_manifest.py') verify --root $assets
if ($LASTEXITCODE -ne 0) { throw 'Asset manifest verification failed; discard output.' }
Write-Host "Published: $dest"
