[CmdletBinding()]
param(
    [ValidateSet('Validate','Start','Stop','Status','Logs','RecoveryStatus','Recover','Restart')][string]$Mode = 'Validate',
    [string]$GameData,
    [string]$CertificateDirectory,
    [string]$DataDirectory,
    [string]$RedisContainer = 'redis7',
    [int]$RedisPort = 16379,
    [switch]$ConfirmExclusiveUse
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$server = Join-Path $root 'GameServer'
if (!$GameData) { $GameData = Join-Path $root 'GameData' }
if (!$DataDirectory) { $DataDirectory = Join-Path $env:LOCALAPPDATA 'MMORPGGame/DockerStack' }
if (!$CertificateDirectory) { $CertificateDirectory = Join-Path $DataDirectory 'certs' }
if ($Mode -in @('RecoveryStatus','Recover','Restart')) {
    if ($Mode -eq 'Restart') { throw 'Automatic restart blocked: external writer fencing is not implemented. Stop explicitly and run RecoveryStatus.' }
    & (Join-Path $PSScriptRoot 'Inspect-DockerRecovery.ps1') -RedisContainer $RedisContainer -RedisPort $RedisPort -DataDirectory $DataDirectory
    if ($Mode -eq 'Recover') { throw 'Claim release blocked: external writer fencing is not implemented.' }
    return
}
. (Join-Path $PSScriptRoot '../Deployment-Helpers.ps1')
$deployment = Get-DeploymentPaths
if ($Mode -eq 'Start' -and (Test-Path -LiteralPath (Join-Path $deployment.Publish 'DockerCandidates/promotion.pending.json'))) { throw 'Unresolved promotion journal. Startup blocked.' }
$config = $deployment.Runtime
$compose = Join-Path $PSScriptRoot 'compose.stack.yaml'
function Invoke-Compose {
    & docker compose -p mmorpg-local -f $compose @args
    if ($LASTEXITCODE -ne 0) { throw "Docker Compose failed: exit $LASTEXITCODE" }
}
function Require-Secret([string]$name) {
    $value = [Environment]::GetEnvironmentVariable($name,'Process')
    if ([string]::IsNullOrEmpty($value) -or $value -match '[\r\n\x00]') { throw "Missing or invalid session secret: $name" }
    return $value
}
if ($Mode -eq 'Start') {
    if (!$ConfirmExclusiveUse) { throw 'Stop all native and other game stacks first; then pass -ConfirmExclusiveUse.' }
    $native = Get-CimInstance Win32_Process | Where-Object { $_.Name -match '^(Game\.)?(Account|Gateway|Zone|Patch|Log)Server\.exe$' -or ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -match 'Game\.(Account|Gateway|Zone|Patch|Log)Server\.dll') }
    if ($native) { throw 'Native game server process detected. Stop it gracefully first.' }
}
$engine = & docker info --format '{{.OSType}}'
if ($LASTEXITCODE -ne 0 -or $engine -ne 'linux') { throw 'Docker Linux engine required.' }
if ($Mode -eq 'Start') {
    $versions = @(foreach ($r in @('account','gateway','zone','patch','log')) {
        $raw = & docker image inspect "mmorpg/${r}:candidate"
        if ($LASTEXITCODE -ne 0) { throw "Missing candidate image: $r" }
        $im = @($raw | Out-String | ConvertFrom-Json)[0]
        $v = $im.Config.Labels.'com.mmorpg.publish.version'
        if ($v) { $v } else { 'legacy' }
    })
    if (@($versions | Sort-Object -Unique).Count -ne 1) { throw 'Mixed candidate image versions. Offline promotion required.' }
}
if ($Mode -eq 'Start') {
    foreach ($role in @('account','gateway','zone')) {
        $ids = @(& docker ps -aq --filter "name=^/mmorpg-local-$role-1$")
        if ($LASTEXITCODE -ne 0) { throw 'Container inventory failed.' }
        foreach ($id in $ids) {
            $raw = & docker inspect $id
            if ($LASTEXITCODE -ne 0) { throw 'Container inspection failed.' }
            $info = @($raw | Out-String | ConvertFrom-Json)[0]
            $mount = @($info.Mounts | Where-Object { $_.Destination -eq '/config' })
            $expected = $config.Replace('\','/').TrimEnd('/')
            if ($mount.Count -ne 1) { throw 'Existing container has unexpected config mounts.' }
            $actual = ([string]$mount[0].Source).Replace('\','/').TrimEnd('/')
            if ($actual -match '^/(?:run/desktop/mnt/host|host_mnt)/([a-zA-Z])/(.*)$') { $actual = $Matches[1] + ':/' + $Matches[2] }
            if ($actual -ine $expected) { throw 'Existing container uses a different config path. Stop and verify recovery before removing old containers; no automatic recreation.' }
        }
    }
}
$vars = @{}
$vars.MMORPG_RUNTIME_CONFIG = $config
$vars.MMORPG_GAMEDATA = [IO.Path]::GetFullPath($GameData)
$vars.MMORPG_CERT_DIR = [IO.Path]::GetFullPath($CertificateDirectory)
$vars.MMORPG_STACK_DATA = [IO.Path]::GetFullPath($DataDirectory)
$secrets = @{}
if ($Mode -in @('Start','Validate')) {
    foreach ($file in @('account.pfx','ca-bundle.pem')) { if (!(Test-Path -LiteralPath (Join-Path $vars.MMORPG_CERT_DIR $file) -PathType Leaf)) { throw "Missing certificate file: $file" } }
    $infra = Get-Content (Join-Path $config 'Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $auth = Get-Content (Join-Path $config 'ServerSecrets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($name in @($infra.MySql.GlobalDB.PasswordEnv,$infra.MySql.GameDB01.PasswordEnv,$auth.GatewayKeyEnv,$auth.ZoneAuthSecretEnv,$auth.AccountAuthSecretEnv,'MMORPG_ACCOUNT_CERTIFICATE_PASSWORD')) {
        if ($name -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { throw 'Invalid secret variable name.' }
        $secrets[$name] = Require-Secret $name
    }
    foreach ($store in @($infra.Redis.GlobalRedis,$infra.Redis.Group01Redis)) { if ($store.PasswordEnv) { $secrets[$store.PasswordEnv] = Require-Secret $store.PasswordEnv } }
    $authNames = @($auth.GatewayKeyEnv,$auth.ZoneAuthSecretEnv,$auth.AccountAuthSecretEnv)
    foreach ($name in $authNames) { if ($secrets[$name].Length -lt 32) { throw "Server authentication secret must contain at least 32 characters: $name" } }
    for ($i=0; $i -lt $authNames.Count; $i++) {
        for ($j=$i+1; $j -lt $authNames.Count; $j++) {
            if ($secrets[$authNames[$i]] -ceq $secrets[$authNames[$j]]) { throw "Distinct server authentication secrets required: $($authNames[$i]), $($authNames[$j])" }
        }
    }
    $secrets.MMORPG_DOCKER_DEVELOPMENT = '1'
    $secrets.MMORPG_ACCOUNT_CERTIFICATE_PATH = '/certs/account.pfx'
    $secrets.SSL_CERT_FILE = '/certs/ca-bundle.pem'
    foreach ($dir in @('recovery','audit','logs')) { New-Item -ItemType Directory -Force -Path (Join-Path $vars.MMORPG_STACK_DATA $dir) | Out-Null }
}
$previous = @{}
$temp = [IO.Path]::GetTempFileName()
try {
    $lines = @($secrets.Keys | Sort-Object | ForEach-Object { "$_=$($secrets[$_])" })
    [IO.File]::WriteAllLines($temp,[string[]]$lines,(New-Object System.Text.UTF8Encoding($false)))
    $vars.MMORPG_STACK_ENV = $temp
    foreach ($key in $vars.Keys) { $previous[$key] = [Environment]::GetEnvironmentVariable($key,'Process'); [Environment]::SetEnvironmentVariable($key,$vars[$key],'Process') }
    switch ($Mode) {
        'Validate' { Invoke-Compose config --quiet; Write-Host '[PASS] Compose configuration and session inputs.' }
        'Start' { Invoke-Compose config --quiet; Invoke-Compose up -d --no-recreate --wait --wait-timeout 180; Invoke-Compose ps }
        'Stop' {
            Invoke-Compose stop
            Invoke-Compose ps -a
            foreach ($role in @('zone','gateway','account')) {
                $state = & docker inspect --format '{{.State.Status}} {{.State.ExitCode}}' "mmorpg-local-$role-1" 2>$null
                if ($LASTEXITCODE -ne 0 -or $state -ne 'exited 0') { Write-Warning "Shutdown not verified for $role. Inspect logs and recovery before restart." }
            }
            Write-Warning 'Durable gateway claim is intentionally retained. Offline fencing and recovery verification are required before release.'
        }
        'Status' { Invoke-Compose ps -a }
        'Logs' { Invoke-Compose logs --tail 100 }
    }
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key],'Process') }
    Remove-Item -LiteralPath $temp -Force
}
