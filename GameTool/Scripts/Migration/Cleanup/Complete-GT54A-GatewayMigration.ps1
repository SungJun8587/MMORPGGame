[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='High')]
param([string]$RepositoryRoot = '', [switch]$Apply)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..'))
}
$root = [IO.Path]::GetFullPath($RepositoryRoot)
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameTool/GameTool.csproj'))) { throw 'Repository root not found' }
$items = @(
    @{ Old='Tools/GatewayFailoverReport.py'; New='GameTool/Scripts/Diagnostics/Gateway/GatewayFailoverReport.py'; Changed=$true },
    @{ Old='Tools/Test-GatewayFailoverReport.py'; New='GameTool/Scripts/Diagnostics/Gateway/Test-GatewayFailoverReport.py'; Changed=$false }
)
$blocked = 0
foreach ($item in $items) {
    $old = Join-Path $root $item.Old
    $new = Join-Path $root $item.New
    if (-not (Test-Path -LiteralPath $old -PathType Leaf)) { Write-Host "[SKIP] Already absent: $($item.Old)"; continue }
    if (-not (Test-Path -LiteralPath $new -PathType Leaf)) { Write-Warning "[BLOCK] New file missing: $($item.New)"; $blocked++; continue }
    $oldText = [IO.File]::ReadAllText($old).TrimStart([char]0xFEFF).Replace("`r`n", "`n")
    $newText = [IO.File]::ReadAllText($new).TrimStart([char]0xFEFF).Replace("`r`n", "`n")
    if ($item.Changed) {
        $from = "SQL = Path(__file__).resolve().parent.parent / 'GameServer/Persistence/Operations/InspectGatewayFailover.sql'"
        $to = "SQL = Path(__file__).resolve().parents[4] / 'GameServer/Persistence/Operations/InspectGatewayFailover.sql'"
        $expected = $oldText.Replace($from, $to)
        if ($expected -eq $oldText -or $expected -cne $newText) { Write-Warning "[BLOCK] Unexpected code differences: $($item.Old)"; $blocked++; continue }
    } elseif ($oldText -cne $newText) { Write-Warning "[BLOCK] Source differs: $($item.Old)"; $blocked++; continue }
    $refs = @()
    foreach ($folder in @('GameTool','Tools')) {
        Get-ChildItem -LiteralPath (Join-Path $root $folder) -File -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in @('.cs','.ps1','.py','.bat','.cmd','.json','.props','.targets') -and $_.FullName -ne $old -and $_.FullName -ne $PSCommandPath -and $_.FullName -notmatch '[\/](bin|obj|__pycache__)[\/]' } |
            ForEach-Object {
                $content = [IO.File]::ReadAllText($_.FullName)
                if ($content.Contains($item.Old) -and $_.FullName -notmatch '[\/]Migration[\/]Cleanup[\/]') { $refs += $_.FullName }
            }
    }
    if ($refs.Count -gt 0) { Write-Warning "[BLOCK] Old path references: $($item.Old) : $($refs -join ', ')"; $blocked++; continue }
    Write-Host "[PASS] Reviewed content and active references: $($item.Old)"
    if ($Apply -and $PSCmdlet.ShouldProcess($old, 'Remove reviewed migrated original')) {
        Remove-Item -LiteralPath $old -Force
        Write-Host "[REMOVED] $($item.Old)"
    }
}
if ($blocked) { Write-Warning "GT54A: $blocked item(s) blocked; originals retained." }
else { Write-Host '[PASS] GT54A audit complete.' }
