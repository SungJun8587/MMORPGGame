param([switch]$Apply,[switch]$IncludeProcessRehearsal)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$compose = Join-Path $PSScriptRoot 'compose.recovery.yml'
$project = 'mmorpg-recovery-' + [Guid]::NewGuid().ToString('N').Substring(0,12)
function Invoke-Checked { param([string]$Exe, [string[]]$Arguments)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed ($LASTEXITCODE)" }
}
$names = @('CORE_DATA_TEST_DB','CORE_TEST_REDIS_HOST','CORE_TEST_REDIS_PORT','CFG12_TEST_MYSQL')
$old = @{}; foreach ($n in $names) { $old[$n] = [Environment]::GetEnvironmentVariable($n,'Process') }
if (-not $Apply) {
    Write-Host '[PLAN] Build servers, start disposable MySQL/Redis, run recovery tests, remove test containers and volumes.'
    Write-Host '[PLAN] Loopback ports: 23306 and 26379. Use -Apply to execute.'
    if ($IncludeProcessRehearsal) { Write-Host '[PLAN] Six sequential and two concurrent diagnostic process cycles on dedicated loopback ports 17443/170xx/171xx.' }
    exit 0
}
$composeStarted = $false
$rehearsalStarted = $false
$rehearsalSucceeded = $false
try {
    # Compile all server entry points before starting disposable infrastructure.
    Invoke-Checked dotnet @('--version')
    foreach ($server in @('AccountServer','GatewayServer','ZoneServer')) {
        Invoke-Checked dotnet @('build',(Join-Path $root "GameServer/$server/Game.$server.csproj"),'-c','Release')
    }
    Invoke-Checked docker @('compose','version')
    foreach ($port in @(23306,26379)) {
        if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { throw "Test port $port already in use." }
    }
    $composeStarted = $true
    Invoke-Checked docker @('compose','-p',$project,'-f',$compose,'up','-d','--wait')
    $env:CORE_DATA_TEST_DB = 'Server=127.0.0.1;Port=23306;Database=mmorpg_recovery_test_local;User ID=recovery_test;Password=recovery-local-only;SslMode=None'
    $env:CORE_TEST_REDIS_HOST = '127.0.0.1'
    $env:CORE_TEST_REDIS_PORT = '26379'
    Invoke-Checked dotnet @('run','--project',(Join-Path $root 'GameTest/ConfigTopologySmoke/ConfigTopologySmoke.csproj'),'-c','Release','--',(Join-Path $root 'GameServer/Config'))
    Invoke-Checked dotnet @('run','--project',(Join-Path $root 'GameTest/Persistence.MySql.Tests/Game.Persistence.MySql.Tests.csproj'))
    Invoke-Checked dotnet @('run','--project',(Join-Path $PSScriptRoot 'Game.RecoveryIntegrationTests.csproj'))
    # Separate clean fixture; never delete recovery evidence from the main test DB.
    Invoke-Checked docker @('compose','-p',$project,'-f',$compose,'exec','-T','mysql','mysql','-uroot','-precovery-local-root','-e',"CREATE DATABASE mmorpg_recovery_test_guard; GRANT ALL ON mmorpg_recovery_test_guard.* TO 'recovery_test'@'%';")
    $env:CORE_DATA_TEST_DB = 'Server=127.0.0.1;Port=23306;Database=mmorpg_recovery_test_guard;User ID=recovery_test;Password=recovery-local-only;SslMode=None'
    Invoke-Checked dotnet @('run','--project',(Join-Path $PSScriptRoot 'Game.RecoveryIntegrationTests.csproj'),'--','--startup-guard-only')
    # CFG32 exact producer + paired guard: separate empty DB in this Compose project only.
    Invoke-Checked docker @('compose','-p',$project,'-f',$compose,'exec','-T','mysql','mysql','-uroot','-precovery-local-root','-e',"CREATE DATABASE cfg12_test_channel; GRANT ALL ON cfg12_test_channel.* TO 'recovery_test'@'%';")
    $env:CFG12_TEST_MYSQL = 'Server=127.0.0.1;Port=23306;Database=cfg12_test_channel;User ID=recovery_test;Password=recovery-local-only;SslMode=None'
    Invoke-Checked dotnet @('run','--project',(Join-Path $root 'GameTest/ChannelClaimSmoke/ChannelClaimSmoke.csproj'),'-c','Release','--','--initialize-fixture')
    # CFG32 complete restart rehearsal, using two new DBs in this invocation's Compose project.
    # Group1 shares one DB across both channel cycles. Group2 uses an independent DB.
    foreach ($g in @(1,2)) {
        $fixture = "cfg12_test_restart_g$g"
        Invoke-Checked docker @('compose','-p',$project,'-f',$compose,'exec','-T','mysql','mysql','-uroot','-precovery-local-root','-e',"CREATE DATABASE $fixture; GRANT ALL ON $fixture.* TO 'recovery_test'@'%';")
        $env:CFG12_TEST_MYSQL = "Server=127.0.0.1;Port=23306;Database=$fixture;User ID=recovery_test;Password=recovery-local-only;SslMode=None"
        Invoke-Checked dotnet @('run','--project',(Join-Path $root 'GameTest/ChannelClaimSmoke/ChannelClaimSmoke.csproj'),'-c','Release','--','--restart-fixture')
    }
    Invoke-Checked dotnet @('test',(Join-Path $root 'Library/Core/Tests/Core.Tests.csproj'),'--filter','FullyQualifiedName~RedisZoneAdmissionTests|FullyQualifiedName~RedisDistributedLeaseTests')
    if ($IncludeProcessRehearsal) {
        $rehearsalStarted = $true
        & (Join-Path $PSScriptRoot 'Run-TopologyProcessRehearsal.ps1') -Root $root -Compose $compose -Project $project
        $rehearsalSucceeded = $true
    }
} finally {
    foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n,$old[$n],'Process') }
    if ($composeStarted -and $rehearsalStarted -and !$rehearsalSucceeded) {
        Write-Warning "Process rehearsal failed. Keep Compose project $project and its evidence; do not clear guards or remove containers while an owned server may still run."
    } elseif ($composeStarted) {
        & docker compose -p $project -f $compose down -v
        if ($LASTEXITCODE -ne 0) { throw "Cleanup failed for $project" }
    }
}
