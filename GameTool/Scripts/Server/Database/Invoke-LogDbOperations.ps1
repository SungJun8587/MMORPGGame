[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('StatusAll','Status','History','CheckUsers','Backup','Restore','BackupHistory','VerifyBackup','CreateUser')][string]$Mode,
    [ValidateRange(0,2147483647)][int]$GroupId=0,
    [string]$BackupPath,[ValidateSet('writer','reader')][string]$Role='writer',[string]$UserHost='localhost',
    [switch]$Apply,[switch]$Offline
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$dll=Join-Path $root 'DatabaseMigrator/Bin/Release/DatabaseMigrator.dll'
if(!(Test-Path -LiteralPath $dll -PathType Leaf)){throw 'Build DatabaseMigrator Release first.'}
$write=$Mode -in @('Backup','Restore','CreateUser')
if($write -and (!$Apply -or !$Offline)){throw 'Stop all writers, review backup, then supply -Apply -Offline.'}
if(!$write -and ($Apply -or $Offline)){throw 'Read-only mode does not accept write switches.'}
if($Mode -in @('Backup','Restore','BackupHistory','VerifyBackup') -and !$BackupPath){throw 'BackupPath required.'}
$cmd=switch($Mode){
    StatusAll {@('--logdb-status-all')}
    Status {@('--logdb-status',"$GroupId")}
    History {@('--logdb-history',"$GroupId")}
    CheckUsers {@('--logdb-check-users',"$GroupId")}
    Backup {@('--logdb-backup',"$GroupId",$BackupPath)}
    Restore {@('--logdb-restore',"$GroupId",$BackupPath)}
    BackupHistory {@('--logdb-backup-history',"$GroupId",$BackupPath)}
    VerifyBackup {@('--logdb-verify-backup',"$GroupId",$BackupPath)}
    CreateUser {@('--logdb-create-user',"$GroupId",$Role,$UserHost)}
}
if($write){$cmd+=@('--apply','--offline')}
$cmd+=@('--server-root',(Join-Path $root 'GameServer'))
& dotnet $dll @cmd
exit $LASTEXITCODE
