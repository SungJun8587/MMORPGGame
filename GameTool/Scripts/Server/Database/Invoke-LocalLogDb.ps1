[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Initialize','Update','Validate','Session')][string]$Mode,
    [switch]$Offline,[switch]$Plan,[string]$AdminUser='root',[string]$UserHost='auto'
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$server=Join-Path $root 'GameServer'
$config=Join-Path $server 'Config'
$write=$Mode -in @('Initialize','Update')
if($Offline -and (!$write -or $Plan)){throw 'Use -Offline only for Initialize or Update, without -Plan.'}
$preview=$Plan -or ($write -and !$Offline)
if(!$preview -and $write -and ($AdminUser -notmatch '^[A-Za-z][A-Za-z0-9_]{0,31}$' -or $UserHost -notmatch '^[A-Za-z0-9][A-Za-z0-9.:-]{0,254}$')){
    throw 'Use a simple admin name and an exact client host or auto.'
}

function Read-LogDbSecret([string]$Label,[bool]$Confirm){
    $first=Read-Host $Label -AsSecureString
    try {
        if(!$first.Length){throw 'Empty password.'}
        $plain=([PSCredential]::new('db',$first)).GetNetworkCredential().Password
        if($Confirm){
            $second=Read-Host "Confirm $Label" -AsSecureString
            try {
                if($plain -cne ([PSCredential]::new('db',$second)).GetNetworkCredential().Password){throw 'Passwords differ.'}
            } finally {$second.Dispose()}
        }
        return $plain
    } finally {$first.Dispose()}
}

function New-LogDbConnection($Store,[string]$User,[string]$Secret){
    $cs=[System.Data.Common.DbConnectionStringBuilder]::new()
    $cs['Server']=[string]$Store.Host
    $cs['Port']=[int]$Store.Port
    $cs['Database']=[string]$Store.Database
    $cs['User ID']=$User
    $cs['Password']=$Secret
    return $cs.get_ConnectionString()
}

$project=Join-Path $root 'DatabaseMigrator/DatabaseMigrator.csproj'
$dll=Join-Path $root 'DatabaseMigrator/Bin/Release/DatabaseMigrator.dll'
$dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
$buildArgs=@('build',$project,'-c','Release','--nologo')
if(!(Test-Path -LiteralPath (Join-Path $root 'SharedPackages.props'))){
    # Source-only checkouts can lack the repository-wide package version import.
    $buildArgs+=@('-p:ImportDirectoryBuildProps=false','-p:MySqlConnectorVersion=2.3.7')
}
& $dotnet @buildArgs
if($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $dll -PathType Leaf)){throw 'DatabaseMigrator build failed.'}
& $dotnet $dll --local-logdb plan --server-root $server
if($LASTEXITCODE -ne 0){throw 'LogDB topology validation failed.'}
if($preview){Write-Host '[PLAN] Configuration only. No MySQL access. Stop all writers and use -Offline to apply.';return}

$topology=Get-Content -LiteralPath (Join-Path $config 'ServerTopology.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$ids=@(0)+@($topology.Groups | Where-Object {$_.Enabled -eq $true} | ForEach-Object {[int]$_.GroupId})
$changes=@{}
$adminSecret=$null
$keep=$false
try {
    foreach($id in $ids){
        if($id -eq 0){$scope='GLOBAL';$key=$topology.Global.LogDB}
        else {$scope='GROUP'+$id.ToString('D2');$key=(@($topology.Groups | Where-Object {[int]$_.GroupId -eq $id})[0].LogDB)}
        $infra=Get-Content -LiteralPath (Join-Path $config 'Infrastructure.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $store=$infra.MySql.PSObject.Properties[[string]$key].Value
        if($store.Host -notin @('127.0.0.1','localhost','::1')){throw 'Only loopback MySQL is supported.'}
        $prefix='MMORPG_LOGDB_'+$scope
        $roles=@('writer','reader')
        if($write){$roles=@('admin')+$roles}
        foreach($role in $roles){
            switch($role){
                'admin'  {$name=$prefix+'_DBA_CONNECTION';$user=$AdminUser}
                'writer' {$name=$prefix+'_CONNECTION';$user=[string]$store.User}
                'reader' {$name=$prefix+'_READONLY_CONNECTION';$user=([string]$store.User)+'_ro'}
            }
            $previous=[Environment]::GetEnvironmentVariable($name,'Process')
            if($previous -and $Mode -ne 'Session'){Write-Host "[ENV] $name";continue}
            if($role -eq 'admin'){
                if(!$adminSecret){$adminSecret=Read-LogDbSecret "MySQL DBA ($AdminUser)" $false}
                $secret=$adminSecret
            } else {
                $secret=Read-LogDbSecret "$scope $role ($user)" ($Mode -eq 'Initialize')
            }
            $changes[$name]=$previous
            [Environment]::SetEnvironmentVariable($name,(New-LogDbConnection $store $user $secret),'Process')
            $secret=$null
        }
    }
    if($Mode -eq 'Session'){
        $keep=$true
        Write-Host '[OK] Writer and reader connections are available in this PowerShell session only. Start GameTool or LogServer here.'
        return
    }
    $command=@($dll,'--local-logdb',$Mode.ToLowerInvariant())
    if($write){$command+=@($UserHost,'--apply','--offline')}
    $command+=@('--server-root',$server)
    & $dotnet @command
    if($LASTEXITCODE -ne 0){throw "Local LogDB $Mode failed. Review the last stage before retrying."}
    Write-Host "[OK] Local LogDB $Mode completed."
} finally {
    if(!$keep){
        foreach($name in $changes.Keys){[Environment]::SetEnvironmentVariable($name,$changes[$name],'Process')}
    }
    $secret=$null
    $adminSecret=$null
}
