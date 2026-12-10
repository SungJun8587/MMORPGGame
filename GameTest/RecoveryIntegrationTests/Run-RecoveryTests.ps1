$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$compose = Join-Path $PSScriptRoot 'compose.recovery.yml'
$project = 'mmorpg-recovery-' + [Guid]::NewGuid().ToString('N').Substring(0,12)
function Invoke-Checked { param([string]$Exe, [string[]]$Arguments)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed ($LASTEXITCODE)" }
}
$names = @('CORE_DATA_TEST_DB','CORE_TEST_REDIS_HOST','CORE_TEST_REDIS_PORT')
$old = @{}; foreach ($n in $names) { $old[$n] = [Environment]::GetEnvironmentVariable($n,'Process') }
$composeStarted = $false
try {
    # Compile all server entry points before starting disposable infrastructure.
    Invoke-Checked dotnet @('--version')
    foreach ($server in @('AccountServer','GatewayServer','ZoneServer')) {
        Invoke-Checked dotnet @('build',(Join-Path $root "GameServer/$server/Game.$server.csproj"),'-c','Release')
    }
    Invoke-Checked docker @('compose','version')
    $composeStarted = $true
    Invoke-Checked docker @('compose','-p',$project,'-f',$compose,'up','-d','--wait')
    $env:CORE_DATA_TEST_DB = 'Server=127.0.0.1;Port=23306;Database=mmorpg_recovery_test_local;User ID=recovery_test;Password=recovery-local-only;SslMode=None'
    $env:CORE_TEST_REDIS_HOST = '127.0.0.1'
    $env:CORE_TEST_REDIS_PORT = '26379'
    Invoke-Checked dotnet @('run','--project',(Join-Path $root 'GameServer/GameTest/Persistence.MySql.Tests/Game.Persistence.MySql.Tests.csproj'))
    Invoke-Checked dotnet @('run','--project',(Join-Path $PSScriptRoot 'Game.RecoveryIntegrationTests.csproj'))
    Invoke-Checked dotnet @('test',(Join-Path $root 'Library/Core/Tests/Core.Tests.csproj'),'--filter','FullyQualifiedName~RedisZoneAdmissionTests|FullyQualifiedName~RedisDistributedLeaseTests')
} finally {
    foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n,$old[$n],'Process') }
    if ($composeStarted) {
        & docker compose -p $project -f $compose down -v
        if ($LASTEXITCODE -ne 0) { Write-Warning "Cleanup failed for $project" }
    }
}
