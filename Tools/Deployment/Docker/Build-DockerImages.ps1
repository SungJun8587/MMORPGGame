[CmdletBinding()]
param([string]$CandidateDirectory,[ValidatePattern('^[a-z0-9][a-z0-9_.-]{0,63}$')][string]$Tag='candidate')
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Publish-VersionHelpers.ps1')
$lock=Enter-PublishLock
try {
    if (!$CandidateDirectory) {
        $latest=Get-ChildItem -LiteralPath $base -Directory | Where-Object { $_.Name -match '^\d{8}-\d{6}-[0-9a-f]{32}$' } | Sort-Object Name -Descending | Select-Object -First 1
        if (!$latest) { throw 'No versioned candidate. Publish All first.' }
        $CandidateDirectory=$latest.FullName
    } elseif (![IO.Path]::IsPathRooted($CandidateDirectory)) { $CandidateDirectory=Join-Path $base $CandidateDirectory }
    $source=(Resolve-Path -LiteralPath $CandidateDirectory).Path
    if ((Split-Path -Parent $source) -ine $base) { throw 'Candidate must be inside managed publish root.' }
    $m=Get-VersionManifest $source
    $engine=& docker info --format '{{.OSType}}'
    if ($LASTEXITCODE -ne 0 -or $engine -ne 'linux') { throw 'Docker Linux engine required.' }
    foreach ($name in $roles) {
        $image='mmorpg/'+$name.ToLowerInvariant()+':'+$m.Version
        & docker build --platform linux/amd64 --file (Join-Path $PSScriptRoot 'Dockerfile.candidate') --build-arg "SERVER=$name" --label "com.mmorpg.publish.version=$($m.Version)" --tag $image $source
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $name" }
        & docker run --rm --network none --entrypoint dotnet $image --list-runtimes
        if ($LASTEXITCODE -ne 0) { throw "Runtime check failed: $name" }
    }
    # Explicit promotion is required once candidate images exist.
    $existing=@(Get-DockerInventory | Where-Object { $_.Tags -match 'mmorpg/(account|gateway|zone|patch|log):candidate' })
    if ($existing.Count) { Write-Host '[STAGED] Existing candidate tags retained. Use Promote-DockerVersion.ps1.'; return }
    if (Test-Path -LiteralPath (Join-Path $base 'promotion.pending.json')) {throw 'Unresolved promotion journal.'}
    # Do not promote tags while game containers exist (including stopped ones).
    $containers=@(& docker ps -aq --filter 'label=com.docker.compose.project=mmorpg-local')
    if ($LASTEXITCODE -ne 0) { throw 'Container inventory failed.' }
    if ($containers.Count) { Write-Host '[STAGED] Version images built. Existing stack retained; promotion requires offline recovery and container removal.'; return }
    foreach ($name in $roles) {
        $repo='mmorpg/'+$name.ToLowerInvariant()
        & docker tag "${repo}:$($m.Version)" "${repo}:$Tag"
        if ($LASTEXITCODE -ne 0) { throw 'Tag promotion failed; do not start until all tags agree.' }
    }
} finally {$lock.Dispose()}
