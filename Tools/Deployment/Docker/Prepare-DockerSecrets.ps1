[CmdletBinding()]
param([switch]$GenerateMissingAuthKeys)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
. (Join-Path $PSScriptRoot '../Deployment-Helpers.ps1')
$deployment = Get-DeploymentPaths
$config = $deployment.Runtime
$infra = Get-Content (Join-Path $config 'Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$auth = Get-Content (Join-Path $config 'ServerSecrets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$authNames = @($auth.GatewayKeyEnv,$auth.ZoneAuthSecretEnv,$auth.AccountAuthSecretEnv)
$names = @($infra.MySql.GlobalDB.PasswordEnv,$infra.MySql.GameDB01.PasswordEnv) + $authNames + @('MMORPG_ACCOUNT_CERTIFICATE_PASSWORD')
foreach ($store in @($infra.Redis.GlobalRedis,$infra.Redis.Group01Redis)) { if ($store.PasswordEnv) { $names += $store.PasswordEnv } }
$vault = Join-Path $env:LOCALAPPDATA 'MMORPGGame/DockerStack/secrets'
New-Item -ItemType Directory -Force -Path $vault | Out-Null
$pending = @{}
foreach ($name in ($names | Sort-Object -Unique)) {
    if ($name -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { throw 'Invalid secret variable name.' }
    $value = [Environment]::GetEnvironmentVariable($name,'Process')
    $stored = Join-Path $vault ($name + '.dpapi')
    if ([string]::IsNullOrWhiteSpace($value) -and (Test-Path -LiteralPath $stored)) {
        $secure = Get-Content -LiteralPath $stored -Raw | ConvertTo-SecureString
        $value = [Net.NetworkCredential]::new('', $secure).Password
    }
    if ([string]::IsNullOrWhiteSpace($value)) {
        if ($GenerateMissingAuthKeys -and $name -in $authNames) {
            $bytes = New-Object byte[] 32
            $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
            try { $rng.GetBytes($bytes); $value = [Convert]::ToBase64String($bytes) } finally { $rng.Dispose() }
        } else {
            $secure = Read-Host "$name" -AsSecureString
            $value = [Net.NetworkCredential]::new('', $secure).Password
        }
    }
    if ([string]::IsNullOrWhiteSpace($value) -or $value -match '[\r\n\x00]') { throw "Invalid secret: $name" }
    $pending[$name] = $value
}
foreach ($name in $authNames) { if ($pending[$name].Length -lt 32) { throw "Authentication key too short: $name" } }
for ($i=0; $i -lt $authNames.Count; $i++) { for ($j=$i+1; $j -lt $authNames.Count; $j++) { if ($pending[$authNames[$i]] -ceq $pending[$authNames[$j]]) { throw 'Authentication keys must be distinct.' } } }
foreach ($name in $pending.Keys) {
    $stored = Join-Path $vault ($name + '.dpapi')
    if (!(Test-Path -LiteralPath $stored)) {
        $encrypted = ConvertTo-SecureString $pending[$name] -AsPlainText -Force | ConvertFrom-SecureString
        [IO.File]::WriteAllText($stored,$encrypted)
    }
    [Environment]::SetEnvironmentVariable($name,$pending[$name],'Process'); Write-Host "[SET] $name" }
