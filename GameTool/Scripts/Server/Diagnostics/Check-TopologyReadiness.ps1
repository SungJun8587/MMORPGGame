# CFG13-18 authenticated read-only observations, with optional isolated Pub/Sub.
[CmdletBinding()]
param(
    [string]$ConfigDir,
    [switch]$All,
    [switch]$PubSub,
    [ValidateRange(1,20)][int]$Samples=3,
    [switch]$SelfTest,
    [int]$GroupId=0,
    [int]$SourceChannel=0,
    [int]$TargetChannel=0,
    [UInt64]$AccountId=0,
    [UInt64]$CharacterId=0,
    [string]$ReservationId=''
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
if(!$ConfigDir){$ConfigDir=Join-Path $root 'GameServer\Config'}
$project=Join-Path $root 'GameTest\TopologyReadiness\TopologyReadiness.csproj'
if(!(Test-Path -LiteralPath $project -PathType Leaf)){throw 'TopologyReadiness project missing.'}
$dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
# Build in the dedicated project; do not modify server binaries/configuration.
$runArgs=@('run','--project',$project,'--configuration','Release','--')
if($SelfTest){
    if($All -or $PubSub -or $GroupId -or $SourceChannel -or $TargetChannel -or $AccountId -or $CharacterId -or $ReservationId){throw 'SelfTest cannot be combined with live options.'}
    $runArgs+=@('--self-test')
}else{
    $ConfigDir=(Resolve-Path -LiteralPath $ConfigDir).Path
    $runArgs+=@('--config',$ConfigDir,'--samples',"$Samples")
    if($All){$runArgs+='--all'}
    if($PubSub){$runArgs+='--pubsub'}
    if($GroupId -or $SourceChannel -or $TargetChannel -or $AccountId -or $CharacterId -or $ReservationId){
        if($GroupId -le 0 -or $SourceChannel -le 0 -or $TargetChannel -le 0 -or $SourceChannel -eq $TargetChannel -or !$AccountId -or !$CharacterId -or $ReservationId -notmatch '^[0-9a-fA-F]{32}$'){throw 'Incomplete or invalid handoff observation parameters.'}
        $runArgs+=@('--handoff',"$GroupId","$SourceChannel","$TargetChannel","$AccountId","$CharacterId",$ReservationId)
    }
}
& $dotnet @runArgs
exit $LASTEXITCODE
