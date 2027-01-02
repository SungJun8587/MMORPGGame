[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$server = Join-Path $root 'GameServer'
. (Join-Path $PSScriptRoot '../Deployment-Helpers.ps1')
$deployment = Get-DeploymentPaths
$config = $deployment.Collectors
$publish = Join-Path $deployment.Publish 'DockerLogServer'
if (!(Test-Path -LiteralPath (Join-Path $publish 'Game.LogServer.dll'))) {
    $candidateRoot = Join-Path $deployment.Publish 'DockerCandidates'
    if (Test-Path -LiteralPath $candidateRoot) {
        $candidate = Get-ChildItem -LiteralPath $candidateRoot -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'LogServer/Game.LogServer.dll') } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if ($candidate) { $publish = Join-Path $candidate.FullName 'LogServer' }
    }
}
$auditDir = Join-Path $server 'AuditLogs'
$infra = Get-Content (Join-Path $server 'Config/Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$profile = Get-Content (Join-Path $server 'Config/Environments/Docker.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($profile.MySqlEndpoint.Host -ne 'host.docker.internal' -or $profile.MySqlEndpoint.Port -ne 3306) { throw 'Unexpected Docker endpoint.' }
. (Join-Path $root 'GameTool/Scripts/Server/Database/DatabaseConnection.ps1')
$vars = @{}
$vars['LOGSERVER_PUBLISH_DIR'] = (Resolve-Path $publish).Path
$vars['DOCKER_CONFIG_DIR'] = (Resolve-Path $config).Path

if (-not (Test-Path -LiteralPath $auditDir -PathType Container)) {
    New-Item -ItemType Directory -Path $auditDir -Force | Out-Null
    Write-Host "[INFO] Created audit directory: $auditDir"
}

$env:AUDIT_LOG_DIR = (Resolve-Path -LiteralPath $auditDir).Path

if (!(Test-Path (Join-Path $publish 'Game.LogServer.dll') -PathType Leaf)) { throw 'Publish LogServer first.' }
foreach ($pair in @(@('Global','GlobalLogDB','MMORPG_LOGDB_GLOBAL_CONNECTION'), @('Group01','LogDB01','MMORPG_LOGDB_GROUP01_CONNECTION'))) {
    $store = $infra.MySql.($pair[1])
    $collector = Get-Content (Join-Path $config ('LogServer.' + $pair[0] + '.json')) -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($store.Database -cne $pair[1] -or $collector.ExpectedDatabase -cne $pair[1] -or $collector.ConnectionStringEnvironment -cne $pair[2] -or $collector.Directory -cne '/audit') { throw 'Unexpected collector mapping.' }
    $secret = [Environment]::GetEnvironmentVariable([string]$store.PasswordEnv, 'Process')
    if (!$secret) { throw ('Missing session credential: ' + $store.PasswordEnv) }
    $endpoint = [pscustomobject]@{ Host=$profile.MySqlEndpoint.Host; Port=$profile.MySqlEndpoint.Port; Database=$store.Database }
    $vars[$pair[2]] = Conn $endpoint ([string]$store.User) $secret
}
$previous = @{}
try {
    foreach ($key in $vars.Keys) { $previous[$key] = [Environment]::GetEnvironmentVariable($key,'Process'); [Environment]::SetEnvironmentVariable($key,$vars[$key],'Process') }
    $os = & docker info --format '{{.OSType}}'
    if ($LASTEXITCODE -ne 0 -or $os -ne 'linux') { throw 'Docker Linux engine required.' }
    $compose = Join-Path $PSScriptRoot 'compose.yaml'
    & docker compose -f $compose --profile checks config --quiet
    if ($LASTEXITCODE -ne 0) { throw 'Compose validation failed.' }
    foreach ($service in @('log-global','log-group01')) {
        & docker compose -f $compose --profile checks run --rm --no-deps $service
        if ($LASTEXITCODE -ne 0) { throw ('Collector check failed: ' + $service) }
    }
    Write-Host '[PASS] Both Docker collector checks completed.'
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key],'Process') }
}
