# Move only the four known original root launchers after the patch is installed.
# Default is read-only plan. -Apply archives original launchers; no file is deleted.
[CmdletBinding()]
param([switch]$Apply)

Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
if (!(Test-Path -LiteralPath (Join-Path $root 'GameServer') -PathType Container)) {
    throw 'MMORPGGame root not found.'
}
$files=@(
    @{ Name='Initialize-Database.bat'; Original='060FD1AEFE17D662D6D9B8C5D52254DE49D02084A98BB2A9A08C0AA5C2226396'; Target='9308BFB72C4846829B349D88786323BBF3BC154153B3CEB9945F19AE6DBDE708' }
    @{ Name='Validate-Database.bat'; Original='E9CCAFF22FD41986E44DD40CA729B70A6ED7C203423A056F3D0D071B1C1F5FA2'; Target='DEBE9CCF5191BCFD6DFB390570611255B90F2F976B6E826AA3856DB3806113AA' }
    @{ Name='Update-DatabaseSchema.bat'; Original='9A2928519F8951388667E0ED5B1ECEC656F06785D37FF9B57EF682ABD1CA66E9'; Target='C00393FAE21853F86362B895815D4590A2BA86713237630F0C443CFD8A072B05' }
    @{ Name='Set-DatabasePasswords.bat'; Original='60431E7BB76AD6FFF4C16E9FE516B62B157BBB47CFFA36E6944D0B99C5F046FA'; Target='C918111A1B9B4D8D3550459081B9D076A5E7EBCFDB82FE82CB74C53AEFFAB7AC' }
)
$pending=@()
foreach($item in $files) {
    $source=Join-Path $root $item.Name
    $target=Join-Path $PSScriptRoot $item.Name
    if (!(Test-Path -LiteralPath $target -PathType Leaf)) {
        throw "Install the new database launcher first: $target"
    }
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $item.Target) {
        throw "New launcher differs from the supplied patch; review manually: $target"
    }
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) {
        if (Test-Path -LiteralPath $source) { throw "Unexpected non-file: $source" }
        Write-Host "[ALREADY MOVED] $($item.Name)"
        continue
    }
    if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $item.Original) {
        throw "Root launcher differs from the uploaded baseline; preserve it and review manually: $source"
    }
    $pending+=@($item)
}
if ($pending.Count -eq 0) { Write-Host '[OK] Root database launcher cleanup already complete.'; return }
$backup=Join-Path $root ('Tools\Backup\DatabaseBatchLayout\{0}_{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'),[guid]::NewGuid().ToString('N').Substring(0,8))
foreach($item in $pending) {
    Write-Host "[MOVE] $($item.Name) -> $backup\$($item.Name).bak"
}
if (!$Apply) { Write-Host '[PLAN ONLY] No files moved. Rerun with -Apply.'; return }
[void][IO.Directory]::CreateDirectory($backup)
foreach($item in $pending) {
    $source=Join-Path $root $item.Name
    $target=Join-Path $PSScriptRoot $item.Name
    if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $item.Original -or
        (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $item.Target) {
        throw "Launcher changed after preflight: $($item.Name)"
    }
    Move-Item -LiteralPath $source -Destination (Join-Path $backup ($item.Name+'.bak'))
    Write-Host "[OK] $($item.Name) now uses its updated launcher under GameTool/Scripts/Server/Database."
}
Write-Host "[OK] Original launchers archived at $backup"
