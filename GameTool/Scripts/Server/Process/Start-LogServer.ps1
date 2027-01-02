# Foreground execution; stop via Ctrl+C or Stop-LogServer.ps1 using the same config.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Config,
    [ValidateSet('Collector','Relay')][string]$Mode='Collector',
    [string]$Binary,
    [switch]$Once,
    [switch]$Replay
)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../..'))
if(!$Binary){$Binary=Join-Path $root 'GameServer/Bin/Release/Game.LogServer.dll'}
$binary=(Resolve-Path -LiteralPath $Binary).Path
$config=(Resolve-Path -LiteralPath $Config).Path
$settings=Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
if($settings.StopFile -and (Test-Path -LiteralPath $settings.StopFile)){throw 'Stop marker exists. Verify the previous process is stopped, then remove that marker manually.'}
if($Replay -and ($Once -or $Mode -ne 'Relay')){throw 'Replay requires Relay mode, without Once.'}
$cli=@($(if($Mode -eq 'Relay'){'--relay'}else{'--config'}),$config)
if($Once){$cli+='--once'}
if($Replay){$cli+='--replay'}
& dotnet $binary @cli
exit $LASTEXITCODE
