[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='High')]
param(
    [string]$RepositoryRoot = '',
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..'))
}
$root = [IO.Path]::GetFullPath($RepositoryRoot)
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameTool/GameTool.csproj') -PathType Leaf)) {
    throw "Invalid repository root: $root"
}
function Normalize([string]$path) {
    return [IO.File]::ReadAllText($path).TrimStart([char]0xFEFF).Replace("`r`n", "`n").TrimEnd("`r", "`n")
}
$items = @(
    @{ Old='Tools/Export-ClientData.py'; New='GameTool/Scripts/Data/Export/Export-ClientData.py'; Kind='Export' },
    @{ Old='Tools/Cache-ClientData.py'; New='GameTool/Scripts/Data/Cache/Cache-ClientData.py'; Kind='Cache' },
    @{ Old='Tools/Sync-ClientData.py'; New='GameTool/Scripts/Data/Sync/Sync-ClientData.py'; Kind='Exact' },
    @{ Old='Tools/ClientDataPolicy.json'; New='GameTool/Scripts/Data/Export/ClientDataPolicy.json'; Kind='Exact' }
)
$failures = 0
foreach ($item in $items) {
    $old = Join-Path $root $item.Old
    $new = Join-Path $root $item.New
    if (-not (Test-Path -LiteralPath $old -PathType Leaf)) { Write-Host "[SKIP] Already absent: $($item.Old)"; continue }
    if (-not (Test-Path -LiteralPath $new -PathType Leaf)) { Write-Warning "[BLOCK] Missing destination: $($item.New)"; $failures++; continue }
    $expected = Normalize $old
    $actual = Normalize $new
    switch ($item.Kind) {
        'Export' {
            $insertion = 'import sys' + "`n" + 'sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "Manifest"))' + "`n"
            $expected = $expected.Replace('from GameDataManifest import write_manifest', $insertion + 'from GameDataManifest import write_manifest')
        }
        'Cache' {
            $expected = $expected.Replace('TOOLS = pathlib.Path(__file__).resolve().parent', @'
DATA = pathlib.Path(__file__).resolve().parents[1]
EXPORT = DATA / "Export"
MANIFEST = DATA / "Manifest"
SYNC = DATA / "Sync"
'@.TrimEnd())
            $expected = $expected.Replace('TOOLS / "ClientDataPolicy.json"', 'EXPORT / "ClientDataPolicy.json"')
            $expected = $expected.Replace('paths += [TOOLS / name for name in ("ClientDataPolicy.json", "GameDataManifest.py", "Export-ClientData.py", "Cache-ClientData.py")]', 'paths += [EXPORT / "ClientDataPolicy.json", MANIFEST / "GameDataManifest.py", EXPORT / "Export-ClientData.py", pathlib.Path(__file__).resolve(), SYNC / "Sync-ClientData.py"]')
            $expected = $expected.Replace('TOOLS / "Export-ClientData.py"', 'EXPORT / "Export-ClientData.py"')
            $expected = $expected.Replace('TOOLS / "Sync-ClientData.py"', 'SYNC / "Sync-ClientData.py"')
            $expected = $expected.Replace('        args.pointer.write_text(', '        args.pointer.parent.mkdir(parents=True, exist_ok=True)' + "`n" + '        args.pointer.write_text(')
        }
    }
    if ($expected -cne $actual) { Write-Warning "[BLOCK] Unexpected source differences: $($item.Old)"; $failures++; continue }
    Write-Host "[PASS] Verified expected migration-only changes: $($item.Old)"
    if (-not $Apply) { continue }
    # Scan code and scripts for explicit references to old relative paths.
    $references = @()
    foreach ($folder in @('GameTool','Tools')) {
        $scan = Join-Path $root $folder
        if (-not (Test-Path -LiteralPath $scan -PathType Container)) { continue }
        foreach ($file in (Get-ChildItem -LiteralPath $scan -Recurse -File)) {
            if (@('.cs','.py','.ps1','.psm1','.bat','.cmd','.json','.xml','.props','.targets') -notcontains $file.Extension.ToLowerInvariant()) { continue }
            if ($file.FullName -eq $old -or $file.FullName -eq $PSCommandPath) { continue }
            # Historical migration scripts describe old paths for audit purposes.
            # Ignore only this known one-time migration script; active scripts are scanned.
            $historical = Join-Path $root 'GameTool/Scripts/Build/Move-GT51A-Scripts.ps1'
            if ([string]::Equals($file.FullName, $historical, [StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($file.FullName -match '[\\/](bin|obj|BuildLogs|__pycache__)[\\/]') { continue }
            try {
                $body = [IO.File]::ReadAllText($file.FullName)
                if ($body.Contains($item.Old) -or $body.Contains($item.Old.Replace('/','\'))) { $references += $file.FullName }
            } catch { $references += $file.FullName }
        }
    }
    if ($references.Count -gt 0) {
        Write-Warning "[BLOCK] Old-path references: $($references -join ', ')"
        $failures++
        continue
    }
    if ($PSCmdlet.ShouldProcess($old, 'Remove reviewed legacy source')) {
        Remove-Item -LiteralPath $old -Force
        Write-Host "[REMOVED] $($item.Old)"
    }
}
if ($failures -gt 0) { throw "GT52B blocked $failures item(s); no blocked file was removed." }
Write-Host '[PASS] GT52B audit completed.'
