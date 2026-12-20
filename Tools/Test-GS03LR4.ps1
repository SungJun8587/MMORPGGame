[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$manifestPath = Join-Path $root 'Docs/GS03L_R4_Full_Manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.format -ne 'GS03L-R4-Full-1' -or @($manifest.files).Count -ne $manifest.manifested_files) {
    throw 'Invalid R4 manifest.'
}
$seen = @{}
$issues = New-Object 'System.Collections.Generic.List[string]'
$passed = 0
foreach ($entry in $manifest.files) {
    $relative = [string]$entry.path
    if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or
        $relative -match '(^|[\\/])\.{1,2}([\\/]|$)' -or $relative.Contains(':') -or $seen.ContainsKey($relative)) {
        throw "Invalid manifest path: $relative"
    }
    $seen[$relative] = $true
    $target = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
        $issues.Add("MISSING $relative")
        continue
    }
    try {
        $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $entry.sha256) {
            $issues.Add("MODIFIED $relative (review local changes; no automatic replacement)")
            continue
        }
        $passed++
    } catch { $issues.Add("UNREADABLE $relative : $($_.Exception.Message)") }
}
Write-Host "GS03L-R4 exact archive verification: $passed / $($manifest.manifested_files)"
foreach ($issue in $issues) { Write-Warning $issue }
if ($issues.Count -gt 0) { throw "R4 verification found $($issues.Count) issue(s); no files were modified." }
Write-Host 'R4 archive verification passed. No build or runtime test was performed.'
