[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='High')]
param(
    [string]$RepositoryRoot = '',
    [switch]$FixReferences,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..'))
}
$root = [IO.Path]::GetFullPath($RepositoryRoot)
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameTool/GameTool.csproj') -PathType Leaf)) {
    throw "Not a GameTool repository root: $root"
}
$oldVerifier = Join-Path $root 'Tools/Verify-ServerPackage.py'
$newVerifier = Join-Path $root 'GameTool/Scripts/Deployment/Patch/Verify-ServerPackage.py'
$serverScript = Join-Path $root 'GameTool/Scripts/Server/Publish-GameServer.ps1'
$legacyServerScript = Join-Path $root 'Tools/Publish-GameServer.ps1'

# This is a narrowly scoped in-place replacement: preserve every other local edit.
# Both relative-path variants are recognized; only an exact verifier invocation is changed.
function Update-ServerReference([string]$file) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return }
    $original = [IO.File]::ReadAllText($file)
    $updated = $original
    $relative = "(Join-Path `$PSScriptRoot 'Verify-ServerPackage.py')"
    $replacement = "(Join-Path `$root 'GameTool/Scripts/Deployment/Patch/Verify-ServerPackage.py')"
    $updated = $updated.Replace($relative, $replacement)
    $updated = $updated.Replace('Tools/Verify-ServerPackage.py', 'GameTool/Scripts/Deployment/Patch/Verify-ServerPackage.py')
    $updated = $updated.Replace('Tools\Verify-ServerPackage.py', 'GameTool\Scripts\Deployment\Patch\Verify-ServerPackage.py')
    if ($updated -eq $original) { Write-Host "[SKIP] No known verifier invocation to change: $file"; return }
    if ($PSCmdlet.ShouldProcess($file, 'Update server verifier reference')) {
        $backup = "$file.GT53B.bak"
        if (Test-Path -LiteralPath $backup) { throw "Backup already exists, refusing overwrite: $backup" }
        [IO.File]::Copy($file, $backup)
        $utf8Bom = New-Object System.Text.UTF8Encoding($true)
        [IO.File]::WriteAllText($file, $updated, $utf8Bom)
        Write-Host "[UPDATED] $file (backup: $backup)"
    }
}
if ($FixReferences) {
    if (-not (Test-Path -LiteralPath $newVerifier -PathType Leaf)) { throw "Missing migrated verifier: $newVerifier" }
    Update-ServerReference $serverScript
    Update-ServerReference $legacyServerScript
}

# Known, reviewed GT53 -> GT53A migration pairs. Any other content blocks deletion.
$known = @(
    @{ Name = 'PatchRelease.py'; SourceHash = '0096A25529C192B67E51E8D916AD0EA0DA254F22C0BD76BD8BFC5B66934C671B'; TargetHash = '26DAA1861B725C423C1C3ECD41703A635A8F6FC47E724B4211BFC4DC93E2C0EF' },
    @{ Name = 'Reissue-PatchRelease.py'; SourceHash = '46C88B11C01D1EBF0F5BDFC35A9C92D280A28CED4F22C89FC6526DBC499623BD'; TargetHash = '49DAF89F3519E44381B0A21F801AE918D59B567D51E8C9DE7AFD971EA08BCBFD' }
)
$blocked = 0
foreach ($entry in $known) {
    $name = $entry.Name
    $source = Join-Path $root "Tools/$name"
    $target = Join-Path $root "GameTool/Scripts/Deployment/Patch/$name"
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { Write-Host "[SKIP] Already absent: Tools/$name"; continue }
    if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { Write-Warning "[BLOCK] Missing target: $target"; $blocked++; continue }
    $srcHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    $dstHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
    if ($srcHash -ne $entry.SourceHash -or $dstHash -ne $entry.TargetHash) {
        Write-Warning "[BLOCK] Unexpected content version: $name. Keep original for manual comparison."
        $blocked++; continue
    }
    Write-Host "[PASS] Reviewed migration version hashes: $name"
    if ($Apply -and $PSCmdlet.ShouldProcess($source, 'Remove reviewed migrated original')) {
        Remove-Item -LiteralPath $source -Force
        Write-Host "[REMOVED] Tools/$name"
    }
}

# Verify-ServerPackage.py is identical in GT53 and the original; require exact hash.
if (Test-Path -LiteralPath $oldVerifier -PathType Leaf) {
    if (-not (Test-Path -LiteralPath $newVerifier -PathType Leaf)) {
        Write-Warning '[BLOCK] Missing new server verifier'; $blocked++
    } elseif ((Get-FileHash -LiteralPath $oldVerifier -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $newVerifier -Algorithm SHA256).Hash) {
        Write-Warning '[BLOCK] Server verifier content differs'; $blocked++
    } else {
        $refs = @()
        foreach ($folder in @('GameTool','Tools')) {
            $scan = Join-Path $root $folder
            if (-not (Test-Path -LiteralPath $scan -PathType Container)) { continue }
            foreach ($file in Get-ChildItem -LiteralPath $scan -Recurse -File) {
                if (@('.cs','.py','.ps1','.bat','.cmd') -notcontains $file.Extension.ToLowerInvariant()) { continue }
                if ($file.FullName -eq $oldVerifier -or $file.FullName -match '[\\/](Migration|bin|obj|__pycache__)[\\/]') { continue }
                $body = [IO.File]::ReadAllText($file.FullName)
                if ($body.Contains('Tools/Verify-ServerPackage.py') -or $body.Contains('Tools\Verify-ServerPackage.py') -or
                    (($file.Name -eq 'Publish-GameServer.ps1') -and $body.Contains("(Join-Path `$PSScriptRoot 'Verify-ServerPackage.py')"))) {
                    $refs += $file.FullName
                }
            }
        }
        if ($refs.Count -gt 0) {
            Write-Warning "[BLOCK] Active server verifier references: $($refs -join ', ')"
            $blocked++
        } else {
            Write-Host '[PASS] Server verifier hashes match; no active old-path references'
            if ($Apply -and $PSCmdlet.ShouldProcess($oldVerifier, 'Remove identical migrated server verifier')) {
                Remove-Item -LiteralPath $oldVerifier -Force
                Write-Host '[REMOVED] Tools/Verify-ServerPackage.py'
            }
        }
    }
}
if ($blocked -gt 0) {
    Write-Warning "GT53B: $blocked item(s) blocked. No blocked original was removed."
} else { Write-Host '[PASS] GT53B migration audit complete.' }
