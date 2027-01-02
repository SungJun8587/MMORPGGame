# CFG09 opt-in local development stack. Windows PowerShell 5.1+.
[CmdletBinding()]
param(
    [ValidateSet('Plan','Validate','Run','OfflineCheck')][string]$Mode = 'Plan',
    [string]$ConfigDir,
    [string]$BinDir,
    [switch]$RequireOfflineReadiness,
    [switch]$CheckAllRoutes,
    [ValidateRange(0,30)][int]$RehearsalStopAfterSec = 0,
    [ValidateRange(10,300)][int]$StartupTimeoutSec = 60,
    [ValidateRange(30,300)][int]$ShutdownTimeoutSec = 45
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$root = Join-Path $repositoryRoot 'GameServer'
if (!(Test-Path -LiteralPath (Join-Path $root 'Config') -PathType Container)) { throw 'GameServer/Config not found in repository.' }
if (!$ConfigDir) { $ConfigDir = Join-Path $root 'Config' }
if (!$BinDir) { $BinDir = Join-Path $root 'Bin\Release' }
$ConfigDir = (Resolve-Path -LiteralPath $ConfigDir).Path
$BinDir = [IO.Path]::GetFullPath($BinDir)
$runtime = Join-Path $root 'Runtime\TopologyStack'
$normalRuntime = $runtime
$normalMarker = Join-Path $runtime 'active.json'
$marker = $normalMarker
$names = @('Infrastructure.json','ServerTopology.json','ServerDefaults.json','ServerSecrets.json')
function Get-Fingerprints {
    return (@($names | ForEach-Object {
        (Get-FileHash -LiteralPath (Join-Path $ConfigDir $_) -Algorithm SHA256).Hash
    }) -join ':')
}
$fingerprint = Get-Fingerprints
$topology = Get-Content -LiteralPath (Join-Path $ConfigDir 'ServerTopology.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$defaults = Get-Content -LiteralPath (Join-Path $ConfigDir 'ServerDefaults.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$infra = Get-Content -LiteralPath (Join-Path $ConfigDir 'Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$secrets = Get-Content -LiteralPath (Join-Path $ConfigDir 'ServerSecrets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$rehearsalFlag = $defaults.Development.PSObject.Properties['EnableProcessRehearsal']
$rehearsal = $null -ne $rehearsalFlag -and $rehearsalFlag.Value -eq $true
$concurrentFlag = $defaults.Development.PSObject.Properties['EnableConcurrentProcessRehearsal']
$concurrent = $null -ne $concurrentFlag -and $concurrentFlag.Value -eq $true
if ($concurrent -and !$rehearsal) { throw 'Concurrent mode requires disposable rehearsal.' }
if ($rehearsal -and $Mode -eq 'Run') {
    if ($RehearsalStopAfterSec -eq 0 -or $RequireOfflineReadiness) { throw 'Disposable rehearsal requires the automatic timed shutdown mode.' }
    if ($ConfigDir -eq (Join-Path $root 'Config')) { throw 'Do not run rehearsal against the managed configuration.' }
    $runtime = Join-Path $ConfigDir 'ProcessRuns'
    $marker = Join-Path $runtime 'active.json'
    $rehearsalResult = Join-Path $ConfigDir 'rehearsal.completed.json'
    if (Test-Path -LiteralPath $rehearsalResult) { throw 'Use a fresh per-run rehearsal configuration directory.' }
} elseif ($RehearsalStopAfterSec -ne 0) { throw 'Timed shutdown is exclusive to disposable process rehearsal.' }

$plan = New-Object 'System.Collections.Generic.List[object]'
function Add-Entry($role, $exe, $g, $c, $gateway, $zone, $ports, $arguments) {
    $key = if ($role -eq 'account') { 'account' } elseif ($role -eq 'gateway') { "g$g-c$c-gw$gateway" } else { "g$g-c$c-zone$zone" }
    $dbRef = '-'
    if ($role -eq 'account') {
        $dbRef = $topology.Global.GlobalDB
        $redisRef = $topology.Global.Redis
    } else {
        $ownerGroup = @($topology.Groups | Where-Object GroupId -eq $g)[0]
        if ($role -eq 'gateway') { $dbRef = $ownerGroup.GameDB }
        $redisRef = $ownerGroup.Redis
    }
    $plan.Add([pscustomobject]@{Role=$role; Key=$key; Exe=(Join-Path $BinDir $exe); Group=$g; Channel=$c; Gateway=$gateway; Zone=$zone; Ports=@($ports); Args=@($arguments); DbRef=$dbRef; RedisRef=$redisRef})
}
$accountEndpoint = [uri]$topology.Global.AccountServer.Endpoint
Add-Entry 'account' 'Game.AccountServer.exe' 0 0 0 0 @($accountEndpoint.Port) @()
foreach ($group in @($topology.Groups)) {
    if ($group.Enabled -ne $true) { continue }
    foreach ($ch in @($group.Channels)) {
        if ($ch.Enabled -ne $true) { continue }
        $gid = [int]$group.GroupId; $cid = [int]$ch.ChannelId
        foreach ($gw in @($ch.Gateways)) {
            $gwid = [int]$gw.GatewayId
            Add-Entry 'gateway' 'Game.GatewayServer.exe' $gid $cid $gwid 0 @([int]$gw.ClientPort,[int]$gw.ZonePort) @('--group',"$gid",'--channel',"$cid",'--gateway',"$gwid")
        }
        foreach ($z in @($ch.Zones)) {
            $zid = [int]$z.ZoneId
            Add-Entry 'zone' 'Game.ZoneServer.exe' $gid $cid ([int]$z.GatewayId) $zid @() @('--group',"$gid",'--channel',"$cid",'--zone',"$zid")
        }
    }
}
# Display configured routes, never values of secret environment variables.
$plan | Select-Object Role,Key,@{n='Ports';e={$_.Ports -join ','}},DbRef,RedisRef | Format-Table -AutoSize | Out-Host
Write-Host "Config: $ConfigDir"
Write-Host "Global heartbeat Redis: $($topology.Global.Redis)"
Write-Host 'Plan only describes enabled topology; it is not a runtime safety certification.'
if ($RequireOfflineReadiness -and $Mode -ne 'Run') { throw 'RequireOfflineReadiness is valid only with Run.' }
if ($CheckAllRoutes -and $Mode -ne 'OfflineCheck') { throw 'CheckAllRoutes requires OfflineCheck.' }
if ($Mode -eq 'Plan') { return }
function Assert-Unchanged {
    if ((Get-Fingerprints) -cne $fingerprint) { throw 'Config changed during launch; stop and rerun after review.' }
}
# Windows ProcessStartInfo.Arguments uses a string; quote tokens and escape trailing backslashes.
function Join-Arguments([string[]]$items) {
    $parts = foreach ($item in $items) {
        if ($item -match '[\r\n"]') { throw 'Invalid quote or newline in argument.' }
        '"' + ($item -replace '(\\+)$','$1$1') + '"'
    }
    return ($parts -join ' ')
}
function Get-Arguments($entry) {
    return @('--topology-dir',$ConfigDir) + $entry.Args
}
function Get-PasswordEnv($registry, [string]$reference) {
    $item = $registry.PSObject.Properties[$reference].Value
    $property = $item.PSObject.Properties['PasswordEnv']
    if ($null -ne $property -and $property.Value) { return [string]$property.Value }
}
# Avoid inheriting configured central database/password/signing credentials into
# Gateway/Zone. This is process environment hygiene, not OS security isolation.
$secretNames = @($secrets.AccountAuthSecretEnv,$secrets.GatewayKeyEnv,$secrets.ZoneAuthSecretEnv)
foreach ($property in @($infra.MySql.PSObject.Properties) + @($infra.Redis.PSObject.Properties)) {
    $password = $property.Value.PSObject.Properties['PasswordEnv']
    if ($null -ne $password -and $password.Value) { $secretNames += [string]$password.Value }
}
function Start-Child($entry, [string]$argumentLine, [bool]$preview) {
    $allowed = @()
    if (!$preview) {
        $allowed += @(Get-PasswordEnv $infra.Redis $topology.Global.Redis)
        if ($entry.Role -eq 'account') {
            $allowed += @(Get-PasswordEnv $infra.MySql $topology.Global.GlobalDB)
            $allowed += @($secrets.AccountAuthSecretEnv,$secrets.GatewayKeyEnv)
        } else {
            $g = @($topology.Groups | Where-Object GroupId -eq $entry.Group)[0]
            $allowed += @(Get-PasswordEnv $infra.Redis $g.Redis)
            $allowed += @($secrets.ZoneAuthSecretEnv)
            if ($entry.Role -eq 'gateway') {
                $allowed += @(Get-PasswordEnv $infra.MySql $g.GameDB)
                $allowed += @($secrets.GatewayKeyEnv)
            }
        }
    }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $entry.Exe
    $psi.Arguments = $argumentLine
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $false
    foreach ($name in $secretNames) {
        if ($name -and $allowed -notcontains $name) { [void]$psi.EnvironmentVariables.Remove([string]$name) }
    }
    if ($rehearsal) { [void]$psi.EnvironmentVariables.Remove("CFG12_TEST_MYSQL") }
    return [System.Diagnostics.Process]::Start($psi)
}
foreach ($entry in $plan) {
    Assert-Unchanged
    if (!(Test-Path -LiteralPath $entry.Exe -PathType Leaf)) { throw "Release executable missing: $($entry.Exe)" }
    $argsLine = Join-Arguments ((Get-Arguments $entry) + @('--validate-topology'))
    $proc = Start-Child $entry $argsLine $true
    try {
        if (!$proc.WaitForExit(30000)) { throw "Validation timed out: $($entry.Key), PID=$($proc.Id). Check that the binary was rebuilt; no process was killed." }
        if ($proc.ExitCode -ne 0) { throw "Topology validation rejected: $($entry.Key)" }
    }
    finally { $proc.Dispose() }
}
Write-Host 'Server topology preview succeeded; no DB/Redis connection was tested.' -ForegroundColor Green
if ($Mode -eq 'Validate') { return }
# Actual stack is single-route except the exact disposable concurrent rehearsal.
$gateways = @($plan | Where-Object Role -eq 'gateway')
$zones = @($plan | Where-Object Role -eq 'zone')
if ($concurrent) {
    if ($gateways.Count -ne 3 -or $zones.Count -ne 3 -or
        (@($gateways | ForEach-Object Gateway | Sort-Object) -join ',') -ne '101,102,201' -or
        @($zones | Where-Object { $_.Zone -ne 1 }).Count -ne 0) { throw 'Concurrent fixture requires three exact routes and Zone1 per route.' }
} elseif ($gateways.Count -ne 1 -or $zones.Count -ne 1 -or (!$rehearsal -and ($gateways[0].Group -ne 1 -or $gateways[0].Channel -ne 1)) -or $zones[0].Zone -ne 1 -or $zones[0].Gateway -ne $gateways[0].Gateway) {
    throw 'Run requires group 1/channel 1, exactly one Gateway and Zone1. Other configurations are preview-only.'
}
if ($defaults.Development.EnableSplitAccountDatabase -ne $true) { throw 'Run requires isolated split development. See CFG05_CFG07_Integration.md.' }
$managedFlag = $defaults.Development.PSObject.Properties['EnableManagedDatabaseNames']
$managed = $false
if ($null -ne $managedFlag) {
    if ($managedFlag.Value -isnot [bool]) { throw 'EnableManagedDatabaseNames must be boolean.' }
    $managed = $managedFlag.Value
}
$groups = @($topology.Groups | Where-Object { $gateways.Group -contains $_.GroupId })
$gameRefs = @($groups | ForEach-Object GameDB)
$redisRefs = @($groups | ForEach-Object Redis)
if ($managed) {
    $accountDb = $infra.MySql.PSObject.Properties[$topology.Global.GlobalDB].Value
    if ($accountDb.Host -cne '127.0.0.1' -or $accountDb.Database -cne 'GlobalDB') { throw 'Managed GlobalDB must be loopback/GlobalDB.' }
    foreach ($g in $topology.Groups) {
        $gameDb = $infra.MySql.PSObject.Properties[$g.GameDB].Value
        $expected = 'GameDB{0:D2}' -f [int]$g.GroupId
        if ($gameDb.Host -cne '127.0.0.1' -or $gameDb.Database -cne $expected) { throw "Managed GameDB must be loopback/$expected." }
    }
}
foreach ($reference in (@($topology.Global.GlobalDB) + $gameRefs)) {
    $db = $infra.MySql.PSObject.Properties[$reference].Value
    if (!$managed -and $db.Database -notlike '*_cfg05_dev') { throw 'Run requires separately provisioned *_cfg05_dev databases.' }
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable([string]$db.PasswordEnv))) { throw "Required DB password environment variable missing: $($db.PasswordEnv)" }
}
$roleSecrets = @(
    (Get-PasswordEnv $infra.MySql $topology.Global.GlobalDB),

    $secrets.AccountAuthSecretEnv,$secrets.GatewayKeyEnv,$secrets.ZoneAuthSecretEnv
) + @($gameRefs | ForEach-Object { Get-PasswordEnv $infra.MySql $_ })
if (@($roleSecrets | Where-Object { [string]::IsNullOrWhiteSpace($_) }).Count -gt 0 -or
    @($roleSecrets | Sort-Object -Unique).Count -ne $roleSecrets.Count) {
    throw 'Account/Game DB and authentication secret environment variable names must be distinct.'
}
foreach ($reference in (@($topology.Global.Redis) + $redisRefs)) {
    $redisPassword = Get-PasswordEnv $infra.Redis $reference
    if ($redisPassword -and $roleSecrets -contains $redisPassword) { throw 'Redis password environment variable aliases an authentication/DB secret.' }
}
foreach ($name in @($secrets.AccountAuthSecretEnv,$secrets.GatewayKeyEnv,$secrets.ZoneAuthSecretEnv)) {
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable([string]$name))) { throw "Required secret environment variable missing: $name" }
}
# Local process and listener detection is conservative. Never kill an unowned process.
[IO.Directory]::CreateDirectory($normalRuntime) | Out-Null
[IO.Directory]::CreateDirectory($runtime) | Out-Null
$lock = $null
$children = New-Object 'System.Collections.Generic.List[object]'
$rehearsalOwner = ''
$rehearsalGateways = @()
$liveChecksPassed = $false
$run = $null; $failure = $false; $markerCreated = $false; $clean = $false
try {
    $lock = [IO.File]::Open((Join-Path $normalRuntime 'supervisor.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    if ($rehearsal -and (Test-Path -LiteralPath $normalMarker)) { throw 'Managed stack has unresolved evidence; rehearsal blocked.' }
    if (Test-Path -LiteralPath $marker) { throw "Unresolved prior run: $marker. Inspect processes and recovery; no automatic marker/guard clearing." }
    $existing = @(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer','Game.PatchServer' -ErrorAction SilentlyContinue)
    if ($existing.Count -gt 0) { throw 'Existing game server process detected. Stop it via its original supervisor first.' }
    $listeners = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | ForEach-Object Port)
    foreach ($entry in $plan) {
        foreach ($port in $entry.Ports) { if ($listeners -contains $port) { throw "TCP port already in use: $port" } }
    }
    if ($CheckAllRoutes) {
        # Validate disabled routes without enabling them or changing the live plan.
        $routeCount = 0
        foreach ($g in @($topology.Groups)) {
            foreach ($c in @($g.Channels)) {
                $gid = [int]$g.GroupId; $cid = [int]$c.ChannelId
                $gw = @($c.Gateways); $zs = @($c.Zones)
                if ($gw.Count -ne 1 -or $zs.Count -ne 1 -or $zs[0].ZoneId -ne 1 -or $zs[0].GatewayId -ne $gw[0].GatewayId) {
                    throw "CFG32 route requires one Gateway and its Zone1: g$gid/c$cid"
                }
                $wid = [int]$gw[0].GatewayId; $zid = [int]$zs[0].ZoneId
                foreach ($port in @([int]$gw[0].ClientPort,[int]$gw[0].ZonePort)) {
                    if ($listeners -contains $port) { throw "CFG32 route port occupied: g$gid/c$cid port=$port" }
                }
                foreach ($role in @('gateway','zone')) {
                    Assert-Unchanged
                    $exe = if ($role -eq 'gateway') { 'Game.GatewayServer.exe' } else { 'Game.ZoneServer.exe' }
                    $idArgs = if ($role -eq 'gateway') { @('--gateway',"$wid") } else { @('--zone',"$zid") }
                    $entry = [pscustomobject]@{Role=$role; Group=$gid; Channel=$cid; Exe=(Join-Path $BinDir $exe)}
                    $argsLine = Join-Arguments (@('--topology-dir',$ConfigDir,'--group',"$gid",'--channel',"$cid") + $idArgs + @('--validate-topology'))
                    $proc = Start-Child $entry $argsLine $true
                    try {
                        if (!$proc.WaitForExit(30000)) { throw "CFG32 preview timed out: g$gid/c$cid $role PID=$($proc.Id); no process killed." }
                        if ($proc.ExitCode -ne 0) { throw "CFG32 preview rejected: g$gid/c$cid $role" }
                    } finally { $proc.Dispose() }
                }
                $routeCount++
                Write-Host "[CFG32 ROUTE PASS] g$gid/c$cid gateway=$wid zone=$zid DB=$($g.GameDB) Redis=$($g.Redis) PREVIEW ONLY"
            }
        }
        Assert-Unchanged
        Write-Host "[CFG32] $routeCount route previews passed; runtime admission and restart NOT verified."
    }
    if ($managed) {
        Assert-Unchanged
        $dbValidator = Join-Path $repositoryRoot 'GameTool\Scripts\Server\Database\Invoke-DatabaseManager.ps1'
        Write-Host '[CFG24] Checking managed databases (read-only)...'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $dbValidator -Mode Validate -Scope Data -ConfigDir $ConfigDir
        if ($LASTEXITCODE -ne 0) { throw 'Managed database preflight failed. No server started.' }
        Assert-Unchanged
    }
    if ($Mode -eq 'OfflineCheck' -or $RequireOfflineReadiness) {
        Assert-Unchanged
        $probe = Join-Path $repositoryRoot 'GameTest\TopologyReadiness\bin\Release\net8.0\TopologyReadiness.dll'
        if (!(Test-Path -LiteralPath $probe -PathType Leaf)) {
            throw 'Build TopologyReadiness in Release before offline observation.'
        }
        Write-Host '[HF6] Observing all configured groups under local supervisor lock (read-only)...'
        & dotnet $probe --config $ConfigDir --all
        if ($LASTEXITCODE -ne 0) { throw 'Offline readiness observation failed; no server started or guard released.' }
        Assert-Unchanged
        if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer','Game.PatchServer' -ErrorAction SilentlyContinue).Count -gt 0) {
            throw 'Game server process appeared during observation.'
        }
        Write-Host '[HF6] Observations passed. External writer fence remains UNVERIFIED; no guard release authorized.'
        if ($Mode -eq 'OfflineCheck') { return }
    }
    $runId = [guid]::NewGuid().ToString('N')
    $run = Join-Path $runtime $runId
    [IO.Directory]::CreateDirectory($run) | Out-Null
    $stackStop = Join-Path $run 'stack.stop'
    $state = [ordered]@{SchemaVersion=1;RunId=$runId;SupervisorPid=$PID;SupervisorStartedUtc=(Get-Process -Id $PID).StartTime.ToUniversalTime().ToString('o');StartedUtc=[DateTime]::UtcNow.ToString('o');ConfigDir=$ConfigDir}
    $tmp = Join-Path $runtime ($runId + '.tmp')
    [IO.File]::WriteAllText($tmp,($state | ConvertTo-Json -Compress))
    [IO.File]::Move($tmp,$marker)
    $markerCreated = $true
    foreach ($entry in $plan) {
        Assert-Unchanged
        if (Test-Path -LiteralPath $stackStop) { break }
        $ready = Join-Path $run ($entry.Key + '.ready.json')
        $status = Join-Path $run ($entry.Key + '.shutdown.json')
        $request = Join-Path $run ($entry.Key + '.stop')
        $argsLine = Join-Arguments ((Get-Arguments $entry) + @('--ready-status-file',$ready,'--shutdown-status-file',$status,'--shutdown-request-file',$request))
        $proc = Start-Child $entry $argsLine $false
        $child = [pscustomobject]@{Entry=$entry;Process=$proc;Ready=$ready;Status=$status;Request=$request}
        $children.Add($child)
        # Persist owned process identity even before the readiness file is written.
        $manifest = [ordered]@{Key=$entry.Key;Pid=$proc.Id;StartedUtc=$proc.StartTime.ToUniversalTime().ToString('o');Exe=$entry.Exe;Ready=$ready;Status=$status;Request=$request}
        $manifestPath = Join-Path $run ($entry.Key + '.process.json')
        $manifestTemp = $manifestPath + '.tmp'
        [IO.File]::WriteAllText($manifestTemp,(ConvertTo-Json -InputObject $manifest -Depth 4))
        [IO.File]::Move($manifestTemp,$manifestPath)
        $deadline = [DateTime]::UtcNow.AddSeconds($StartupTimeoutSec)
        $registered = $false
        while ([DateTime]::UtcNow -lt $deadline) {
            foreach ($started in $children) {
                $started.Process.Refresh()
                if ($started.Process.HasExited) { throw "Server exited during startup: $($started.Entry.Key)" }
            }
            if (Test-Path -LiteralPath $ready) {
                $receipt = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json
                if ($receipt.schemaVersion -ne 1 -or $receipt.processId -ne $proc.Id -or $receipt.role -cne $entry.Role) { throw "Invalid ready receipt: $($entry.Key)" }
                if ($entry.Role -ne 'account') {
                    $id = if ($entry.Role -eq 'gateway') { $entry.Gateway } else { $entry.Zone }
                    $instance = 'g{0:D2}:c{1:D2}:{2:D2}' -f $entry.Group,$entry.Channel,$id
                    if ($receipt.groupId -ne $entry.Group -or $receipt.channelId -ne $entry.Channel -or
                        $receipt.gatewayId -ne $entry.Gateway -or $receipt.instance -cne $instance) {
                        throw "Readiness scope mismatch: $($entry.Key)"
                    }
                }
                if ($rehearsal) {
                    if ($entry.Role -eq 'account' -and ($receipt.groupId -ne $gateways[0].Group -or
                        $receipt.channelId -ne $gateways[0].Channel -or $receipt.gatewayId -ne $gateways[0].Gateway)) {
                        throw 'Account readiness scope mismatch.'
                    }
                    $ownedListeners = @(Get-NetTCPConnection -OwningProcess $proc.Id -State Listen -ErrorAction SilentlyContinue)
                    foreach ($listener in $ownedListeners) {
                        if ($entry.Ports -notcontains $listener.LocalPort -or $listener.LocalAddress -notin @('127.0.0.1','::1')) {
                            throw "Unexpected rehearsal listener: $($entry.Key)"
                        }
                    }
                    foreach ($port in $entry.Ports) {
                        if (@($ownedListeners | Where-Object LocalPort -eq $port).Count -eq 0) {
                            throw "Missing owned rehearsal listener: $($entry.Key) port=$port"
                        }
                    }
                }
                $registered = $true
                Write-Host "[READY] $($entry.Key) PID=$($proc.Id)" -ForegroundColor Green
                break
            }
            # During startup, do not interrupt until the server exposes its control loop or timeout.
            Start-Sleep -Milliseconds 250
        }
        if (!$registered) { throw "Readiness timeout: $($entry.Key)" }
    }
    # BAT05 stack-wide receipt: only after all plan entries individually proved ready.
    if ($children.Count -eq $plan.Count -and !(Test-Path -LiteralPath $stackStop)) {
        $readyChildren=@()
        foreach($child in $children) {
            $child.Process.Refresh()
            if ($child.Process.HasExited) { throw "Server exited before stack readiness: $($child.Entry.Key)" }
            $readyChildren+=@([ordered]@{Key=$child.Entry.Key;Pid=$child.Process.Id;StartedUtc=$child.Process.StartTime.ToUniversalTime().ToString('o')})
        }
        $readyReceipt=[ordered]@{SchemaVersion=1;RunId=$runId;SupervisorPid=$PID;Children=$readyChildren;ReadyUtc=[DateTime]::UtcNow.ToString('o')}
        $readyTemp=Join-Path $run 'stack.ready.tmp'
        [IO.File]::WriteAllText($readyTemp,($readyReceipt | ConvertTo-Json -Depth 5 -Compress))
        [IO.File]::Move($readyTemp,(Join-Path $run 'stack.ready.json'))
        Write-Host '[STACK READY] All registered servers are ready.' -ForegroundColor Green
    }
    if ($concurrent) {
        if (!(Test-Path -LiteralPath (Join-Path $run 'stack.ready.json'))) { throw 'Concurrent stack readiness missing.' }
        $fixtureProject = Join-Path $repositoryRoot 'GameTest/ChannelClaimSmoke/ChannelClaimSmoke.csproj'
        & dotnet run --project $fixtureProject -c Release --no-build -- --process-live-check
        if ($LASTEXITCODE -ne 0) { throw 'Concurrent live route checks failed. Verify developer HTTPS certificate trust and inspect evidence.' }
        foreach ($child in $children) {
            $child.Process.Refresh()
            if ($child.Process.HasExited) { throw "Server exited during concurrent checks: $($child.Entry.Key)" }
        }
        $liveChecksPassed = $true
    }
    Write-Host 'Use Tools/Deployment/Local/Stop-LocalStack.bat from another console for ordered shutdown.'
    $rehearsalDeadline = if ($rehearsal) { [DateTime]::UtcNow.AddSeconds($RehearsalStopAfterSec) } else { [DateTime]::MaxValue }
    while (!(Test-Path -LiteralPath $stackStop)) {
        foreach ($child in $children) {
            $child.Process.Refresh()
            if ($child.Process.HasExited) { throw "Unexpected exit: $($child.Entry.Key)" }
        }
        if ($rehearsal -and [DateTime]::UtcNow -ge $rehearsalDeadline) {
            if ($children.Count -ne $plan.Count -or !(Test-Path -LiteralPath (Join-Path $run 'stack.ready.json'))) {
                throw 'Timed rehearsal cannot stop before complete readiness.'
            }
            [IO.File]::WriteAllText($stackStop,'stop')
            break
        }
        Start-Sleep -Milliseconds 300
    }
} catch {
    $failure = $true
    Write-Host "[STACK ERROR] $($_.Exception.Message)" -ForegroundColor Red
} finally {
    if ($markerCreated) {
        $clean = $true
        # Stop Zone -> Gateway -> Account. If an owned live process cannot stop,
        # keep its dependencies alive; never force-kill or delete recovery data.
        for ($i = $children.Count - 1; $i -ge 0; $i--) {
            $child = $children[$i]; $proc = $child.Process
            try {
                $proc.Refresh()
                $wasLive = !$proc.HasExited
                if (!$wasLive) { throw "Process exited before supervisor shutdown: $($child.Entry.Key)" }
                if ($wasLive) {
                    $deadline = [DateTime]::UtcNow.AddSeconds($ShutdownTimeoutSec)
                    do {
                        # Startup may not yet have consumed/cleared an early stale stop file.
                        # Recreate only this run's signal while the same owned process lives.
                        if (!(Test-Path -LiteralPath $child.Request)) { [IO.File]::WriteAllText($child.Request,'stop') }
                        Start-Sleep -Milliseconds 300
                        $proc.Refresh()
                    } while (!$proc.HasExited -and [DateTime]::UtcNow -lt $deadline)
                    if (!$proc.HasExited) { throw "Shutdown timeout; keeping dependencies alive: $($child.Entry.Key)" }
                }
                if ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $child.Status)) {
                    throw "Missing clean shutdown receipt or nonzero exit: $($child.Entry.Key)"
                }
                $receipt = Get-Content -LiteralPath $child.Status -Raw | ConvertFrom-Json
                $hooks = @($receipt.hooks)
                if ($receipt.schemaVersion -ne 1 -or $receipt.processId -ne $proc.Id -or $receipt.exitCode -ne 0 -or
                    $hooks.Count -eq 0 -or @($hooks | Where-Object outcome -ne 'Completed').Count -gt 0 -or
                    @($hooks | Where-Object name -eq 'server-stop').Count -ne 1) {
                    throw "Shutdown receipt rejected: $($child.Entry.Key)"
                }
                if ($child.Entry.Role -eq 'gateway') {
                    # MainArgs wraps the host's flat diagnostic fields in diagnostics.
                    $d = $receipt.diagnostics
                    if ($null -eq $d -or $d.kind -cne 'gateway' -or
                        $d.groupId -ne $child.Entry.Group -or $d.channelId -ne $child.Entry.Channel -or
                        $d.gatewayId -ne $child.Entry.Gateway -or
                        $d.startupGuardOwner -isnot [string] -or $d.startupGuardOwner -cnotmatch '^[0-9a-f]{32}$' -or
                        $d.startupGuardOwner -ceq '00000000000000000000000000000000') {
                        throw 'Gateway shutdown identity or scope mismatch.'
                    }
                    foreach ($field in @('available','shutdownCompleted','clientDrainSucceeded','zoneDrainSucceeded','sqlInventoryVerified','startupGuardOwnerVerified','shutdownWriterVerified','flushSucceeded')) {
                        $value = $d.PSObject.Properties[$field]
                        if ($null -eq $value -or $value.Value -isnot [bool] -or !$value.Value) {
                            throw "Gateway shutdown evidence missing or unsuccessful: $field"
                        }
                    }
                    foreach ($field in @('faulted','externalFenceVerified','startupGuardReleased')) {
                        $value = $d.PSObject.Properties[$field]
                        if ($null -eq $value -or $value.Value -isnot [bool] -or $value.Value) {
                            throw "Unexpected gateway shutdown evidence: $field"
                        }
                    }
                    foreach ($field in @('pendingAfterFlush','droppedAfterFlush','durablePendingAfterFlush')) {
                        $value = $d.PSObject.Properties[$field]
                        if ($null -eq $value -or ($value.Value -isnot [int] -and $value.Value -isnot [long]) -or $value.Value -ne 0) {
                            throw "Gateway shutdown inventory not empty: $field"
                        }
                    }
                    foreach ($field in @('shutdownAccountProducerVerified','shutdownZoneProducerVerified','shutdownRedisLeaseVerified')) {
                        $value = $d.PSObject.Properties[$field]
                        if ($null -eq $value -or $value.Value -isnot [bool]) { throw "Gateway writer coverage missing: $field" }
                    }
                    if (!$d.shutdownRedisLeaseVerified) { throw 'Gateway shutdown Redis lease was not verified.' }
                    if (!$d.shutdownAccountProducerVerified -or !$d.shutdownZoneProducerVerified) {
                        Write-Warning 'Producer coverage incomplete; this receipt cannot authorize guard release or channel switching.'
                    }
                    if ($rehearsal -and !$d.shutdownAccountProducerVerified) { throw 'Rehearsal requires the bound diagnostic producer.' }
                    if ($rehearsal) {
                        $rehearsalOwner = [string]$d.startupGuardOwner
                        if ($concurrent -and $rehearsalOwner -cne $defaults.Development.ConcurrentGuardOwners[([int]$child.Entry.Group - 1)]) { throw 'Fixture anchor owner mismatch.' }
                        $rehearsalGateways += [ordered]@{Group=$child.Entry.Group;Channel=$child.Entry.Channel;Gateway=$child.Entry.Gateway;GuardOwner=$rehearsalOwner}
                    }
                    Write-Host '[GATEWAY EVIDENCE] Local shutdown diagnostics verified; external fence and SQL guard release remain unverified.' 
                }
                Write-Host "[STOPPED] $($child.Entry.Key)" -ForegroundColor Green
            } catch {
                $clean = $false
                Write-Host "[STOP ERROR] $($_.Exception.Message)" -ForegroundColor Red
                # Preserve writer dependencies if the live child did not complete cleanly,
                # including a failed receipt after stopping a Zone.
                break
            }
        }
        if ($clean -and !$failure -and $rehearsal) {
            try {
                Assert-Unchanged
                if ($children.Count -ne $plan.Count -or !(Test-Path -LiteralPath (Join-Path $run 'stack.ready.json')) -or
                    ([string]::IsNullOrWhiteSpace($rehearsalOwner)) -or $rehearsalGateways.Count -ne $gateways.Count) { throw 'Incomplete process rehearsal evidence.' }
                $result = [ordered]@{SchemaVersion=1;RunId=$runId;RunDir=$run;Group=$gateways[0].Group;Channel=$gateways[0].Channel;Gateway=$gateways[0].Gateway;GuardOwner=$rehearsalOwner;CompletedUtc=[DateTime]::UtcNow.ToString('o')}
                if ($concurrent) {
                    $result = [ordered]@{SchemaVersion=2;RunId=$runId;RunDir=$run;Gateways=$rehearsalGateways;LiveChecksPassed=$liveChecksPassed;CompletedUtc=[DateTime]::UtcNow.ToString('o')}
                }
                $resultTemp = $rehearsalResult + '.tmp'
                [IO.File]::WriteAllText($resultTemp,($result | ConvertTo-Json -Depth 6 -Compress))
                [IO.File]::Move($resultTemp,$rehearsalResult)
            } catch { $clean = $false; $failure = $true; Write-Host ('[REHEARSAL ERROR] ' + $_.Exception.Message) }
        }
        if ($clean -and !$failure) {
            Remove-Item -LiteralPath $marker
            Write-Host 'All launched processes completed their shutdown hooks. Database guards remain subject to offline review.'
        } else {
            $failure = $true
            Write-Host "Run evidence retained: $run. Restart blocked by active.json; do not clear before offline verification." -ForegroundColor Yellow
        }
    }
    foreach ($child in $children) { $child.Process.Dispose() }
    if ($null -ne $lock) { $lock.Dispose() }
}
if ($failure) { exit 1 }
