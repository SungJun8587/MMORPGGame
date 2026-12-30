# CFG19-23. Default is offline plan; mutating modes require explicit switches.
[CmdletBinding()]
param(
    [ValidateSet('Plan','Initialize','Update','Validate','Audit','CopyAccounts')][string]$Mode='Plan',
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
$persistence=Join-Path $root 'GameServer\Persistence'
$project=Join-Path $root 'GameTest\DatabaseProvisioner\DatabaseProvisioner.csproj'
if($Mode -in @('Initialize','Update','CopyAccounts') -and (!$Apply -or !$Offline)){throw 'Changes require -Apply -Offline. Stop every writer and verify backup first.'}
$cli=@('run','--project',$project,'--configuration','Release','--','--mode',$Mode,'--config',$ConfigDir,'--persistence',$persistence,'--user-host',$UserHost)
if($Apply){$cli+='--apply'}
if($Offline){$cli+='--offline'}
if($ExistingUsers){$cli+='--existing-users'}
if($ResumeCompleted){$cli+='--resume-completed'}
if($SourceDatabase){$cli+=@('--source',$SourceDatabase)}
$dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
& $dotnet @cli
exit $LASTEXITCODE
