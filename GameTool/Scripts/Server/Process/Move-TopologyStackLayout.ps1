# One-time migration: archive only the exact CFG09 legacy launchers.
[CmdletBinding()]
param([switch]$Apply)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$runtime = Join-Path $repo 'GameServer/Runtime/TopologyStack'
$pairs = @(
    @{Old='GameServer/Scripts/Start-TopologyStack.ps1'; New='GameTool/Scripts/Server/Process/Start-TopologyStack.ps1'; Hash='45BEC56A6F6DA2032F2D65525118D78F89A7D9B0E79257728D0D02BD3E9ADCD3'}
    @{Old='GameServer/Scripts/Stop-TopologyStack.ps1'; New='GameTool/Scripts/Server/Process/Stop-TopologyStack.ps1'; Hash='30FFA2DB7D90D4B3B40B6B093A1500F8A6D8A089002A17CD6CB60A352C713238'}
    @{Old='GameServer/Start-TopologyStack.bat'; New='Start-TopologyStack.bat'; Hash='37B02CAEF638A739E1959332D438E7E4843951BFC11386A778CCAD604335C1B0'}
    @{Old='GameServer/Stop-TopologyStack.bat'; New='Stop-TopologyStack.bat'; Hash='ECA038A47B3CFC8478F9EA193E792BA0AEBF9DFFE7C1841DB42DB77A30E6CEA2'}
    @{Old='GameServer/Validate-TopologyStack.bat'; New='Validate-TopologyStack.bat'; Hash='65CFC8AEEB3931A20BA7F4564AEEB5F0FFC6F8F78A6513E15B05CC7A9F7028E8'}
 )
$pending = @()
foreach ($pair in $pairs) {
    $new = Join-Path $repo $pair.New
    if (!(Test-Path -LiteralPath $new -PathType Leaf)) { throw "New CFG10 file missing: $($pair.New)" }
    $old = Join-Path $repo $pair.Old
    if (!(Test-Path -LiteralPath $old -PathType Leaf)) { continue }
    if ((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -cne $pair.Hash) {
        throw "Legacy file modified; preserve and compare manually: $($pair.Old)"
    }
    $pending += $pair
    Write-Host "Archive: $($pair.Old) -> runtime migration backup"
}
if (!$Apply) { Write-Host 'Preview only. Specify -Apply after stopping servers.'; return }
if ($pending.Count -eq 0) { Write-Host 'No legacy files found.'; return }
[IO.Directory]::CreateDirectory($runtime) | Out-Null
$lock = [IO.File]::Open((Join-Path $runtime 'supervisor.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    if (Test-Path -LiteralPath (Join-Path $runtime 'active.json')) { throw 'Stack active/recovery pending; migration blocked.' }
    if (@(Get-Process -Name 'Game.AccountServer','Game.GatewayServer','Game.ZoneServer' -ErrorAction SilentlyContinue).Count -gt 0) { throw 'Stop game servers before migration.' }
    $backup = Join-Path $runtime ('LayoutBackup-' + [guid]::NewGuid().ToString('N'))
    foreach ($pair in $pending) {
        $old = Join-Path $repo $pair.Old
        if ((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -cne $pair.Hash) { throw "Legacy file changed: $($pair.Old)" }
        $target = Join-Path $backup $pair.Old
        [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
        [IO.File]::Move($old,$target)
    }
    Write-Host "Migration complete. Preserved original files in: $backup"
} finally { $lock.Dispose() }
