# DBM04: shared CLI bridge; build explicitly before execution.
[CmdletBinding()]
param(
    [ValidateSet('Plan','Initialize','Update','Validate','Audit','CopyAccounts','Status','History')][string]$Mode='Plan',
    [string]$ConfigDir,
    [switch]$Apply,
    [switch]$Offline,
    [switch]$ExistingUsers,
    [switch]$ResumeCompleted,
    [string]$UserHost='localhost',
    [string]$SourceDatabase
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
if(!$ConfigDir){$ConfigDir=Join-Path $root 'GameServer\Config'}
$ConfigDir=(Resolve-Path -LiteralPath $ConfigDir).Path
$persistence=Join-Path $root 'DatabaseMigrator'
$exe=Join-Path $persistence 'Bin\Release\DatabaseMigrator.exe'
if(!(Test-Path -LiteralPath $exe -PathType Leaf)){throw 'DatabaseMigrator Release executable missing. Run Build-DatabaseMigrator.bat first.'}
$commands=@{Plan='plan';Initialize='init';Update='migrate';Validate='validate';Audit='audit';CopyAccounts='copy-accounts';Status='status';History='history'}
if($Mode -in @('Initialize','Update','CopyAccounts') -and (!$Apply -or !$Offline)){throw 'Changes require -Apply -Offline. Stop every writer and verify backup first.'}
$cli=@($commands[$Mode],'--config',$ConfigDir,'--migration-root',$persistence,'--server-root',(Join-Path $root 'GameServer'),'--user-host',$UserHost)
if($Apply){$cli+='--apply'}
if($Offline){$cli+='--offline'}
if($ExistingUsers){$cli+='--existing-users'}
if($ResumeCompleted){$cli+='--resume-completed'}
if($SourceDatabase){$cli+=@('--source',$SourceDatabase)}
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
& $exe @cli
exit $LASTEXITCODE
