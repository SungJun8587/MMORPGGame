[CmdletBinding()]
param(
    [ValidateSet('Plan','Create','Drop','Reset','Update','Validate','Backup','Status','History','Legacy','Session','Audit','CopyAccounts','EnvironmentPlan')][string]$Mode='Plan',
    [switch]$Apply,[switch]$Offline,[switch]$ExistingUsers,
    [ValidateSet('All','Data')][string]$Scope='All',
    [string]$ConfigDir,[string]$BackupRoot,[string]$SourceDatabase,
    [ValidateSet('Local','Docker','Production')][string]$Environment='Local',
    [switch]$SharedPassword, [string]$AdminUser='root',[string]$UserHost='localhost'
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$server=Join-Path $root 'GameServer'
$canonical=(Resolve-Path -LiteralPath (Join-Path $server 'Config')).Path
if(!$ConfigDir){$ConfigDir=$canonical}
$ConfigDir=(Resolve-Path -LiteralPath $ConfigDir).Path
$migration=Join-Path $root 'DatabaseMigrator'
$dll=Join-Path $migration 'Bin/Release/DatabaseMigrator.dll'
if($Scope -eq 'All' -and $ConfigDir -ne $canonical){throw 'All DB management uses the canonical GameServer/Config directory.'}
if($Mode -eq 'EnvironmentPlan'){
    if($Apply -or $Offline -or $Scope -ne 'All'){throw 'EnvironmentPlan is offline preview only.'}
    & python (Join-Path $PSScriptRoot '../Configuration/Validate-ServerEnvironment.py') --config $ConfigDir --environment $Environment --server-root $server
    exit $LASTEXITCODE
}
if($Mode -eq 'Session'){
    if($Apply -or $Offline -or $Scope -ne 'All'){throw 'Session accepts no write options.'}
    if($AdminUser -notmatch '^[A-Za-z][A-Za-z0-9_]{0,31}$'){throw 'Invalid DBA user.'}
    $infra=Get-Content -LiteralPath (Join-Path $ConfigDir 'Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $top=Get-Content -LiteralPath (Join-Path $ConfigDir 'ServerTopology.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    function Get-Secret([string]$Label){
        $s=Read-Host $Label -AsSecureString
        try{if(!$s.Length){throw 'Empty password.'};return ([PSCredential]::new('db',$s)).GetNetworkCredential().Password}
        finally{$s.Dispose()}
    }
    function SecretFor([string]$envName,[string]$user,[string]$label){
        if(!$envName){throw 'PasswordEnv required.'}
        if(!$pending.ContainsKey($envName)){
            if($SharedPassword -and $user -ceq $AdminUser){$pending[$envName]=$pending['MMO_DB_ADMIN_PASSWORD']}
            else{$pending[$envName]=Get-Secret $label}
        }
        return $pending[$envName]
    }
    . (Join-Path $PSScriptRoot 'DatabaseConnection.ps1')
    $pending=@{}; $secret=$null
    try{
        $pending['MMO_DB_ADMIN_USER']=$AdminUser
        $pending['MMO_DB_ADMIN_PASSWORD']=Get-Secret "MySQL DBA ($AdminUser)"
        $refs=@([string]$top.Global.GlobalDB)+@($top.Groups | ForEach-Object {[string]$_.GameDB})
        foreach($ref in $refs){
            $store=$infra.MySql.PSObject.Properties[$ref].Value
            $null=SecretFor ([string]$store.PasswordEnv) ([string]$store.User) "$ref ($($store.User))"
        }
        foreach($id in (@(0)+@($top.Groups | ForEach-Object {[int]$_.GroupId}))){
            if($id -eq 0){$scopeName='GLOBAL';$ref=$top.Global.LogDB}
            else{$scopeName='GROUP'+$id.ToString('D2');$ref=(@($top.Groups | Where-Object {[int]$_.GroupId -eq $id})[0].LogDB)}
            $store=$infra.MySql.PSObject.Properties[[string]$ref].Value
            $prefix='MMORPG_LOGDB_'+$scopeName
            $pending[$prefix+'_DBA_CONNECTION']=Conn $store $AdminUser $pending['MMO_DB_ADMIN_PASSWORD']
            $secret=SecretFor ([string]$store.PasswordEnv) ([string]$store.User) "$ref writer ($($store.User))"
            $pending[$prefix+'_CONNECTION']=Conn $store ([string]$store.User) $secret
            $readerUser=if($store.PSObject.Properties['ReaderUser']){[string]$store.ReaderUser}else{([string]$store.User)+'_ro'}
            $readerEnv=if($store.PSObject.Properties['ReaderPasswordEnv']){[string]$store.ReaderPasswordEnv}else{$prefix+'_READER_PASSWORD'}
            $secret=SecretFor $readerEnv $readerUser "$ref reader ($readerUser)"
            $pending[$prefix+'_READONLY_CONNECTION']=Conn $store $readerUser $secret
        }
        foreach($name in $pending.Keys){[Environment]::SetEnvironmentVariable($name,[string]$pending[$name],'Process')}
        Write-Host '[OK] Credentials available in this PowerShell session only. Run the database batches or GameTool from here.'
    }finally{$pending.Clear();$secret=$null}
    return
}
if(!(Test-Path -LiteralPath $dll -PathType Leaf)){throw 'Build DatabaseMigrator Release first: Build-DatabaseMigrator.bat'}
if($Apply -xor $Offline){throw 'Use -Apply and -Offline together.'}
if($Scope -eq 'Data'){
    # Server supervisor intentionally checks only data DBs (log collectors are independent).
    if($Mode -notin @('Plan','Validate','Status','History','Audit','CopyAccounts')){throw 'Use All scope for general DB management.'}
    $cmd=@($dll,@{Plan='plan';Validate='validate';Status='status';History='history';Audit='audit';CopyAccounts='copy-accounts'}[$Mode],
        '--config',$ConfigDir,'--migration-root',$migration,'--server-root',$server)
    if($SourceDatabase){$cmd+=@('--source',$SourceDatabase)}
}else{
    if($Mode -in @('Audit','CopyAccounts')){throw 'Use -Scope Data for account-only diagnostics.'}
    $cmd=@($dll,'--all-db',$Mode.ToLowerInvariant(),'--server-root',$server,'--migration-root',$migration,'--user-host',$UserHost)
    if($BackupRoot){$cmd+=@('--backup-root',$BackupRoot)}
    if($ExistingUsers){$cmd+='--existing-users'}
}
if($Apply){$cmd+=@('--apply','--offline')}
& dotnet @cmd
exit $LASTEXITCODE
