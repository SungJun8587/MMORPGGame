# Invoked only from Run-RecoveryTests in its own disposable Compose project.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Root,
    [Parameter(Mandatory=$true)][string]$Compose,
    [Parameter(Mandatory=$true)][string]$Project
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Project -cnotmatch '^mmorpg-recovery-[0-9a-f]{12}$' -or
    (Resolve-Path -LiteralPath $Compose).Path -ne (Join-Path $PSScriptRoot 'compose.recovery.yml')) {
    throw 'Dedicated runner-owned Compose project required.'
}
function Invoke-CheckedLocal([string]$Exe,[string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed ($LASTEXITCODE)" }
}
function Assert-NoServers {
    if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer','Game.PatchServer' -ErrorAction SilentlyContinue).Count -gt 0) {
        throw 'Game server process still running. Preserve fixture and evidence; no force stop.'
    }
}
Assert-NoServers
foreach ($port in @(17443,15080,17000,17100,17001,17101,17020,17120)) {
    if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { throw "Rehearsal port $port already in use." }
}
# Use the local developer HTTPS certificate, without generating or trusting certificates here.
Invoke-CheckedLocal dotnet @('dev-certs','https','--check')
$gameData = Join-Path $Root 'GameData'
if (!(Test-Path -LiteralPath $gameData -PathType Container)) { throw 'GameData directory required for actual game server startup.' }
$stack = Join-Path $Root 'GameTool/Scripts/Server/Process/Start-TopologyStack.ps1'
$fixtureProject = Join-Path $Root 'GameTest/ChannelClaimSmoke/ChannelClaimSmoke.csproj'
$evidenceRoot = Join-Path $Root "GameServer/Runtime/TopologyRehearsal/$Project"
if (Test-Path -LiteralPath $evidenceRoot) { throw 'Rehearsal evidence directory already exists.' }
[IO.Directory]::CreateDirectory($evidenceRoot) | Out-Null
Write-Host "[PROCESS REHEARSAL] Evidence: $evidenceRoot"
$secretNames = @('CFG12_TEST_MYSQL','CFG32_PROCESS_ACCOUNT_PASSWORD','CFG32_PROCESS_GAME1_PASSWORD','CFG32_PROCESS_GAME2_PASSWORD','CFG32_PROCESS_AUTH','CFG32_PROCESS_GATEWAY','CFG32_PROCESS_ZONE')
# Prevent ambient managed MMO credentials reaching fixture server children.
$secretNames += @(Get-ChildItem Env: | Where-Object Name -like 'MMO_*' | ForEach-Object Name)
$secretNames = @($secretNames | Sort-Object -Unique)
$old = @{}
foreach ($name in $secretNames) { $old[$name] = [Environment]::GetEnvironmentVariable($name,'Process') }
function Set-FixtureDb([string]$Database) {
    $env:CFG12_TEST_MYSQL = "Server=127.0.0.1;Port=23306;Database=$Database;User ID=recovery_test;Password=recovery-local-only;SslMode=None"
}
function Save-Json([string]$Path,$Value) {
    [IO.File]::WriteAllText($Path,($Value | ConvertTo-Json -Depth 100),(New-Object System.Text.UTF8Encoding($false)))
}
function New-DbRef([string]$Name,[string]$EnvName) {
    return [ordered]@{Host='127.0.0.1';Port=23306;Database=$Name;User='recovery_test';PasswordEnv=$EnvName}
}
function New-RedisRef([int]$Index) { return [ordered]@{Host='127.0.0.1';Port=26379;Database=$Index} }
function New-Channel([int]$Group,[int]$Channel,[int]$SelectedGroup,[int]$SelectedChannel) {
    $gateway = $Group*100+$Channel
    $offset = if ($Group -eq 1) { $Channel-1 } else { 20 }
    return [ordered]@{ChannelId=$Channel;Name="Channel $Channel";Enabled=($Group -eq $SelectedGroup -and $Channel -eq $SelectedChannel);
        Gateways=@([ordered]@{GatewayId=$gateway;ClientBind='127.0.0.1';ZoneBind='127.0.0.1';Host='127.0.0.1';ClientPort=(17000+$offset);ZonePort=(17100+$offset)});
        Zones=@([ordered]@{ZoneId=1;GatewayId=$gateway})}
}
try {
    foreach ($name in $secretNames) { [Environment]::SetEnvironmentVariable($name,$null,'Process') }
    foreach ($name in @('CFG32_PROCESS_ACCOUNT_PASSWORD','CFG32_PROCESS_GAME1_PASSWORD','CFG32_PROCESS_GAME2_PASSWORD')) {
        [Environment]::SetEnvironmentVariable($name,'recovery-local-only','Process')
    }
    foreach ($name in @('CFG32_PROCESS_AUTH','CFG32_PROCESS_GATEWAY','CFG32_PROCESS_ZONE')) {
        [Environment]::SetEnvironmentVariable($name,([Guid]::NewGuid().ToString('N')+[Guid]::NewGuid().ToString('N')),'Process')
    }
    foreach ($database in @('cfg32_process_account_cfg05_dev','cfg32_process_g1_cfg05_dev','cfg32_process_g2_cfg05_dev')) {
        Invoke-CheckedLocal docker @('compose','-p',$Project,'-f',$Compose,'exec','-T','mysql','mysql','-uroot','-precovery-local-root','-e',"CREATE DATABASE $database; GRANT ALL ON $database.* TO 'recovery_test'@'%';")
        Set-FixtureDb $database
        Invoke-CheckedLocal dotnet @('run','--project',$fixtureProject,'-c','Release','--','--process-init')
    }
    $infra = [ordered]@{SchemaVersion=1;MySql=[ordered]@{
        AccountDB=(New-DbRef 'cfg32_process_account_cfg05_dev' 'CFG32_PROCESS_ACCOUNT_PASSWORD')
        GameDB01=(New-DbRef 'cfg32_process_g1_cfg05_dev' 'CFG32_PROCESS_GAME1_PASSWORD')
        GameDB02=(New-DbRef 'cfg32_process_g2_cfg05_dev' 'CFG32_PROCESS_GAME2_PASSWORD')
    };Redis=[ordered]@{GlobalRedis=(New-RedisRef 0);Group01Redis=(New-RedisRef 1);Group02Redis=(New-RedisRef 2)};
        MySqlDefaults=[ordered]@{MaximumPoolSize=16;ConnectionTimeout=5;DefaultCommandTimeout=10}}
    $secrets = [ordered]@{SchemaVersion=1;GatewayKeyEnv='CFG32_PROCESS_GATEWAY';ZoneAuthSecretEnv='CFG32_PROCESS_ZONE';AccountAuthSecretEnv='CFG32_PROCESS_AUTH'}
    # Use explicit canonical diagnostic options; no live config, features, secrets,
    # journal or database setting is copied from the managed environment.
    $defaults = [ordered]@{SchemaVersion=1;
        GatewayServer=[ordered]@{Options=[ordered]@{Name='GatewayServer';MaxSessionCount=64;WorkerThreadCnt=1;ZoneMaxSessionCount=8;ZoneWorkerThreadCnt=1;HeartbeatIntervalMs=2000;HeartbeatTimeoutMs=10000;ClientMaxPacketsPerSec=120;ClientMaxSendQueueBytes=1048576;ClientIdleTimeoutMs=300000;AdminCommands=$false;SchemaDir='';PlayerJournalPath='';SaveFlushIntervalMs=1000;SaveBatchSize=100;RequireAccountAuth=$true;AuthTokenTtlSec=43200;MaxCharactersPerAccount=5;GameDataDir=$gameData};
            Features=[ordered]@{Session=[ordered]@{Namespace=$null;SingleAccountSession=$true};World=[ordered]@{EnableAccountClaims=$false;Endpoint=$null;Id=$null;Key=$null;StagingZoneEndpoint=$null};Account=[ordered]@{TicketOnly=$true}}};
        ZoneServer=[ordered]@{Options=[ordered]@{Name='ZoneServer';WorkerThreadCnt=1;ZoneKind=1;Capacity=500;TickIntervalMs=50;MinX=0;MinY=0;MaxX=1000;MaxY=1000;CellSize=50;SpawnX=100;SpawnY=100;RespawnDelayMs=5000;RespawnInvulnMs=3000;AllowPvp=$false;AllowDuel=$true;GameDataDir=$gameData;MonsterThinkIntervalMs=100;MaxMonsterCount=20000;MetricsIntervalMs=30000;RequestGuardEnabled=$true;AdminCommands=$false;RecoveryDirectory=(Join-Path $evidenceRoot 'LegacyRecovery')};
            Features=[ordered]@{MultiGateway=[ordered]@{SecondaryGateways='';EnableGameplay=$false;EnableDiscovery=$false};World=[ordered]@{Endpoint=$null;Id=$null;Key=$null};Diagnostics=[ordered]@{ProbeSecret=''};Admission=[ordered]@{Enabled=$false}}};
        Heartbeat=[ordered]@{Enabled=$true;TtlSeconds=15;IntervalSeconds=5};
        AccountServer=[ordered]@{TokenTtlSec=43200;TicketProvider='Redis'};
        PatchServer=[ordered]@{Patch=[ordered]@{Root='../PatchStore';Release='REPLACE_WITH_RELEASE_ID'}};
        Development=[ordered]@{EnableSplitAccountDatabase=$true;EnableManagedDatabaseNames=$false;EnableGroupClaimDiagnostic=$true;EnableProcessRehearsal=$true;ScopedRecoveryRoot=(Join-Path $evidenceRoot 'ScopedRecovery')}}
    $routes = @([pscustomobject]@{Group=1;Channel=1},[pscustomobject]@{Group=1;Channel=2},[pscustomobject]@{Group=2;Channel=1})
    foreach ($route in $routes) {
        $g = [int]$route.Group
        $c = [int]$route.Channel
        $gateway = $g*100+$c
        foreach ($cycle in @(1,2)) {
            Assert-NoServers
            $config = Join-Path $evidenceRoot "g$g-c$c-cycle$cycle"
            [IO.Directory]::CreateDirectory($config) | Out-Null
            $topology = [ordered]@{SchemaVersion=1;Global=[ordered]@{AccountDB='AccountDB';Redis='GlobalRedis';AccountServer=[ordered]@{Endpoint='https://localhost:17443'};PatchServer=[ordered]@{Endpoint='http://127.0.0.1:15080'}};
                Groups=@(
                    [ordered]@{GroupId=1;Name='Group 1';Enabled=($g -eq 1);GameDB='GameDB01';Redis='Group01Redis';Channels=@((New-Channel 1 1 $g $c),(New-Channel 1 2 $g $c))},
                    [ordered]@{GroupId=2;Name='Group 2';Enabled=($g -eq 2);GameDB='GameDB02';Redis='Group02Redis';Channels=@((New-Channel 2 1 $g $c))}
                )}
            Save-Json (Join-Path $config 'Infrastructure.json') $infra
            Save-Json (Join-Path $config 'ServerSecrets.json') $secrets
            Save-Json (Join-Path $config 'ServerDefaults.json') $defaults
            Save-Json (Join-Path $config 'ServerTopology.json') $topology
            Write-Host "[PROCESS REHEARSAL] g$g/c$c/gw$gateway cycle=$cycle"
            Invoke-CheckedLocal powershell.exe @('-NoProfile','-ExecutionPolicy','Bypass','-File',$stack,'-Mode','Run','-ConfigDir',$config,'-RehearsalStopAfterSec','5','-StartupTimeoutSec','120','-ShutdownTimeoutSec','120')
            Assert-NoServers
            $receipt = Join-Path $config 'rehearsal.completed.json'
            if (!(Test-Path -LiteralPath $receipt -PathType Leaf)) { throw 'Missing completed supervisor evidence.' }
            Set-FixtureDb "cfg32_process_g${g}_cfg05_dev"
            Invoke-CheckedLocal dotnet @('run','--project',$fixtureProject,'-c','Release','--','--process-rotate',"$c","$cycle",$receipt)
        }
    }
    Write-Host '[PROCESS REHEARSAL PASS] Six actual Account/Gateway/Zone start and stop cycles.'
    foreach ($epoch in @(3,4)) {
        Assert-NoServers
        $anchors = @()
        foreach ($g in @(1,2)) {
            Set-FixtureDb "cfg32_process_g${g}_cfg05_dev"
            $output = @(& dotnet run --project $fixtureProject -c Release -- --process-anchor)
            if ($LASTEXITCODE -ne 0) { throw "Group $g fixture anchor failed." }
            $owner = @($output | Where-Object { $_ -cmatch '^CFG32_ANCHOR=[0-9a-f]{32}$' })
            if ($owner.Count -ne 1) { throw "Group $g anchor evidence missing." }
            $anchors += $owner[0].Substring(13)
        }
        $config = Join-Path $evidenceRoot "concurrent-epoch$epoch"
        [IO.Directory]::CreateDirectory($config) | Out-Null
        $defaults.Development['EnableConcurrentProcessRehearsal'] = $true
        $defaults.Development['ConcurrentGuardOwners'] = $anchors
        $topology.Groups[0].Enabled = $true
        $topology.Groups[1].Enabled = $true
        foreach ($groupEntry in $topology.Groups) {
            foreach ($channelEntry in $groupEntry.Channels) { $channelEntry.Enabled = $true }
        }
        Save-Json (Join-Path $config 'Infrastructure.json') $infra
        Save-Json (Join-Path $config 'ServerSecrets.json') $secrets
        Save-Json (Join-Path $config 'ServerDefaults.json') $defaults
        Save-Json (Join-Path $config 'ServerTopology.json') $topology
        Write-Host "[CONCURRENT REHEARSAL] epoch=$epoch; one Account + three Gateway + three Zone"
        Invoke-CheckedLocal powershell.exe @('-NoProfile','-ExecutionPolicy','Bypass','-File',$stack,'-Mode','Run','-ConfigDir',$config,'-RehearsalStopAfterSec','10','-StartupTimeoutSec','120','-ShutdownTimeoutSec','120')
        Assert-NoServers
        $receipt = Join-Path $config 'rehearsal.completed.json'
        if (!(Test-Path -LiteralPath $receipt -PathType Leaf)) { throw 'Missing concurrent supervisor evidence.' }
        foreach ($route in $routes) {
            Set-FixtureDb "cfg32_process_g$($route.Group)_cfg05_dev"
            Invoke-CheckedLocal dotnet @('run','--project',$fixtureProject,'-c','Release','--','--process-rotate-concurrent',"$($route.Channel)","$epoch",$receipt)
        }
    }
    Write-Host '[CONCURRENT REHEARSAL PASS] Two seven-process cycles; shared AccountServer, group-local channel guards and producer epochs verified. Diagnostic only.'
} finally {
    foreach ($name in $secretNames) { [Environment]::SetEnvironmentVariable($name,$old[$name],'Process') }
}
