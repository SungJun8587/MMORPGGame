# Stop the supervised local stack, then perform read-only offline checks.
[CmdletBinding()]
param([ValidateRange(30,900)][int]$WaitTimeoutSec=300,[switch]$NonInteractive,[switch]$IncludeRecoveryTests,[switch]$IncludeProcessRehearsal)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try {
    $repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
    $config = Join-Path $repo 'GameServer\Config'
    $infra = Get-Content -LiteralPath (Join-Path $config 'Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $secrets = Get-Content -LiteralPath (Join-Path $config 'ServerSecrets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $stop = Join-Path $PSScriptRoot 'Stop-TopologyStack.ps1'
    $start = Join-Path $PSScriptRoot 'Start-TopologyStack.ps1'
    foreach ($path in @($stop,$start)) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing script: $path" }
    }
    $names = @($secrets.AccountAuthSecretEnv,$secrets.GatewayKeyEnv,$secrets.ZoneAuthSecretEnv)
    foreach ($item in @($infra.MySql.PSObject.Properties) + @($infra.Redis.PSObject.Properties)) {
        $property = $item.Value.PSObject.Properties['PasswordEnv']
        if ($null -ne $property -and $property.Value) { $names += [string]$property.Value }
    }
    Write-Host '[1/4] Checking credential environment variables...'
    foreach ($name in @($names | Sort-Object -Unique)) {
        if ([string]$name -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { throw 'Invalid credential environment variable name.' }
        if (![string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name,'Process'))) { continue }
        if ($NonInteractive) { throw "Missing environment variable: $name" }
        $secure = Read-Host "Enter $name" -AsSecureString
        try {
            if ($secure.Length -eq 0) { throw "Empty credential: $name" }
            $credential = [PSCredential]::new('secret',$secure)
            [Environment]::SetEnvironmentVariable($name,$credential.GetNetworkCredential().Password,'Process')
        } finally { $secure.Dispose() }
    }
    Write-Host '[2/4] Building TopologyReadiness (Release)...'
    & dotnet build (Join-Path $repo 'GameTest\TopologyReadiness\TopologyReadiness.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'TopologyReadiness build failed; no stop requested.' }
    Write-Host '[3/4] Requesting graceful shutdown and waiting...'
    & $stop -WaitForExit -WaitTimeoutSec $WaitTimeoutSec
    if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer','Game.PatchServer' -ErrorAction SilentlyContinue).Count -gt 0) {
        throw 'Server processes remain (including standalone PatchServer). Stop them normally before retrying.'
    }
    if ($IncludeRecoveryTests -or $IncludeProcessRehearsal) {
        $runner = Join-Path $repo 'GameTest\RecoveryIntegrationTests\Run-RecoveryTests.ps1'
        if (!(Test-Path -LiteralPath $runner -PathType Leaf)) { throw "Missing integration runner: $runner" }
        Write-Host '[RECOVERY] Running isolated MySQL/Redis restart and fencing integration tests...'
        $runnerArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$runner,'-Apply')
        if ($IncludeProcessRehearsal) { $runnerArgs += '-IncludeProcessRehearsal' }
        & powershell.exe @runnerArgs
        if ($LASTEXITCODE -ne 0) { throw 'Isolated recovery tests failed; managed DBs not modified.' }
    }
    Write-Host '[4/4] Running OfflineCheck...'
    & $start -Mode OfflineCheck -ConfigDir $config -CheckAllRoutes
    Write-Host '[PASS] Offline observations passed. External writer fence remains unverified.' -ForegroundColor Green
    exit 0
} catch {
    Write-Host ('[FAILED] ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}
