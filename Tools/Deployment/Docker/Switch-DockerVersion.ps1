[CmdletBinding()]
param([ValidatePattern('^\d{8}-\d{6}-[0-9a-f]{32}$')][string]$Version,[switch]$Rollback,[switch]$Apply)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Publish-VersionHelpers.ps1')
$lock=Enter-PublishLock
function Read-Image([string]$ref) {
    $raw=& docker image inspect $ref
    if ($LASTEXITCODE -ne 0) {throw "Missing image: $ref"}
    @($raw | Out-String | ConvertFrom-Json)[0]
}
function Assert-Offline {
    $ids=@(& docker ps -aq --filter 'label=com.docker.compose.project=mmorpg-local')
    if ($LASTEXITCODE -ne 0 -or $ids.Count) {throw 'Remove stopped game containers after recovery verification first.'}
    $native=Get-CimInstance Win32_Process | Where-Object {$_.Name -match '^(Game\.)?(Account|Gateway|Zone|Patch|Log)Server\.exe$' -or ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -match 'Game\.(Account|Gateway|Zone|Patch|Log)Server\.dll')}
    if ($native) {throw 'Native game server detected.'}
}
try {
    $statePath=Join-Path $base 'deployment-state.json'
    $pending=Join-Path $base 'promotion.pending.json'
    if (Test-Path -LiteralPath $pending) {throw 'Unresolved promotion journal. Inspect and reconcile before another switch.'}
    $state=if (Test-Path -LiteralPath $statePath) {Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json}
    $old=@(foreach ($r in $roles) {
        $repo='mmorpg/'+$r.ToLowerInvariant(); $i=Read-Image "${repo}:candidate"
        [pscustomobject]@{Repo=$repo;Id=$i.Id;Version=$i.Config.Labels.'com.mmorpg.publish.version'}
    })
    if ($Rollback) {
        if ($Version -or !$state -or @($state.Previous).Count -ne 5) {throw 'Rollback requires previous recorded image set.'}
        $target=@($state.Previous)
    } else {
        if (!$Version) {throw 'Specify -Version explicitly.'}
        $null=Get-VersionManifest (Join-Path $base $Version)
        $target=@(foreach ($r in $roles) {
            $repo='mmorpg/'+$r.ToLowerInvariant(); $i=Read-Image "${repo}:$Version"
            if ($i.Config.Labels.'com.mmorpg.publish.version' -cne $Version) {throw "Version label mismatch: $repo"}
            [pscustomobject]@{Repo=$repo;Id=$i.Id;Version=$Version}
        })
    }
    if (@($target.Version | Sort-Object -Unique).Count -gt 1) {throw 'Mixed target versions.'}
    foreach ($o in $old) {
        $t=@($target | Where-Object Repo -ceq $o.Repo)
        if ($t.Count -ne 1) {throw 'Invalid target role set.'}
        $null=Read-Image $t[0].Id
        Write-Host "[PLAN] $($o.Repo): $($o.Id) -> $($t[0].Id)"
    }
    if (!$Apply) {Write-Host '[PREVIEW] No tags changed.';return}
    Assert-Offline
    if ((Read-Host 'External writers fenced, SQL recovery verified and claim released? [Y/N]') -ine 'Y') {return}
    Assert-Offline
    $stamp=[DateTime]::UtcNow.ToString('yyyyMMddHHmmss')+'-'+[guid]::NewGuid().ToString('N').Substring(0,8)
    $record=[ordered]@{SchemaVersion=1;Utc=[DateTime]::UtcNow.ToString('o');Selected=$target;Previous=$old;State='SelectedNotHealthVerified'}
    $record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $pending -Encoding UTF8
    try {
        foreach ($o in $old) {
            & docker tag $o.Id "$($o.Repo):rollback-$stamp"
            if ($LASTEXITCODE -ne 0) {throw 'Rollback tag failed.'}
        }
        foreach ($t in $target) {
            & docker tag $t.Id "$($t.Repo):candidate"
            if ($LASTEXITCODE -ne 0) {throw 'Candidate tag failed.'}
        }
        foreach ($t in $target) {if ((Read-Image "$($t.Repo):candidate").Id -cne $t.Id) {throw 'Tag verification failed.'}}
        $tmp=$statePath+'.tmp'
        $record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $tmp -Encoding UTF8
        if (Test-Path -LiteralPath $statePath) {[IO.File]::Replace($tmp,$statePath,$null)} else {[IO.File]::Move($tmp,$statePath)}
        Add-Content -LiteralPath (Join-Path $base 'deployment-history.jsonl') -Value ($record | ConvertTo-Json -Depth 8 -Compress) -Encoding UTF8
        Remove-Item -LiteralPath $pending
        Write-Host '[PASS] Candidate selection complete. Start separately and verify health/login/save.'
    } catch {
        foreach ($o in $old) { & docker tag $o.Id "$($o.Repo):candidate"; if ($LASTEXITCODE -ne 0) {Write-Warning "Restore failed: $($o.Repo)"} }
        throw 'Promotion failed. Journal retained; startup blocked until manual reconciliation.'
    }
} finally {$lock.Dispose()}
