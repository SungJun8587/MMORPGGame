# Shared version inventory; all mutating scripts use the same exclusive file lock.
. (Join-Path $PSScriptRoot '../Deployment-Helpers.ps1')
$deployment = Get-DeploymentPaths
$base = Join-Path $deployment.Publish 'DockerCandidates'
$roles = @('Account','Gateway','Zone','Patch','Log')
function Assert-PlainTree([string]$path) {
    $item = Get-Item -LiteralPath $path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point: $path" }
    if ($item.PSIsContainer) { foreach ($child in Get-ChildItem -LiteralPath $path -Force) { Assert-PlainTree $child.FullName } }
}
function Enter-PublishLock {
    New-Item -ItemType Directory -Force -Path $base | Out-Null
    Assert-PlainTree $base
    [IO.File]::Open((Join-Path $base '.publish.lock'), 'OpenOrCreate','ReadWrite','None')
}
function Get-ArtifactInventory([string]$path) {
    Assert-PlainTree $path
    foreach ($f in Get-ChildItem -LiteralPath $path -Recurse -File -Force | Sort-Object FullName) {
        $rel = $f.FullName.Substring($path.Length).TrimStart('\','/').Replace('\','/')
        if ($rel -eq 'publish-manifest.json') { continue }
        [pscustomobject]@{Path=$rel; Bytes=$f.Length; SHA256=(Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash}
    }
}
function Test-Complete([string]$path) {
    foreach ($n in $roles) { foreach ($ext in @('dll','deps.json','runtimeconfig.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $path "${n}Server/Game.${n}Server.$ext") -PathType Leaf)) { return $false }
    } }
    return $true
}
function Get-VersionManifest([string]$path) {
    $m = Get-Content -LiteralPath (Join-Path $path 'publish-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($m.SchemaVersion -ne 1 -or $m.Version -cne (Split-Path -Leaf $path) -or $m.State -ne 'Complete' -or !(Test-Complete $path)) { throw "Invalid complete manifest: $path" }
    $actual = @(Get-ArtifactInventory $path)
    if (($actual | ConvertTo-Json -Depth 5 -Compress) -cne (@($m.Files) | ConvertTo-Json -Depth 5 -Compress)) { throw "Artifact mismatch: $path" }
    $m
}
function Get-DockerInventory {
    $ids = @(& docker image ls -aq --no-trunc | Sort-Object -Unique)
    if ($LASTEXITCODE -ne 0) { throw 'Image inventory failed.' }
    foreach ($id in $ids) {
        $raw = & docker image inspect $id
        if ($LASTEXITCODE -ne 0) { throw 'Image inspection failed.' }
        $i = @($raw | Out-String | ConvertFrom-Json)[0]
        [pscustomobject]@{Id=$i.Id; Tags=($i.RepoTags -join ','); Version=$i.Config.Labels.'com.mmorpg.publish.version'}
    }
}
