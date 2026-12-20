[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$manifest = Get-Content -LiteralPath (Join-Path $root 'Docs/GS03L_R2_Manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.format -ne 'GS03L-R2-1' -or @($manifest.files).Count -ne $manifest.managed_paths) {
    throw 'Invalid GS03L-R2 manifest.'
}
$strictUtf8 = [System.Text.UTF8Encoding]::new($false, $true)
$sha = [Security.Cryptography.SHA256]::Create()
$seen = @{}
$issues = New-Object 'System.Collections.Generic.List[string]'
$passed = 0
try {
    foreach ($entry in $manifest.files) {
        $relative = [string]$entry.path
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or
            $relative -match '(^|[\\/])\.{1,2}([\\/]|$)' -or $seen.ContainsKey($relative)) {
            throw "Invalid or duplicate manifest path: $relative"
        }
        $seen[$relative] = $true
        $target = Join-Path $root $relative
        if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
            $issues.Add("MISSING $relative")
            continue
        }
        try {
            $bytes = [IO.File]::ReadAllBytes($target)
            $text = $strictUtf8.GetString($bytes)
            if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }
            $text = $text.Replace("`r`n", "`n").Replace("`r", "`n")
            $hash = [BitConverter]::ToString($sha.ComputeHash($strictUtf8.GetBytes($text))).Replace('-','').ToLowerInvariant()
            if ($hash -ne $entry.normalized_sha256) {
                $issues.Add("MODIFIED $relative (review local changes; do not blindly overwrite)")
                continue
            }
            if ($relative.EndsWith('.cs', [StringComparison]::OrdinalIgnoreCase) -and
                ($bytes.Length -lt 3 -or $bytes[0] -ne 0xEF -or $bytes[1] -ne 0xBB -or $bytes[2] -ne 0xBF)) {
                $issues.Add("NO_UTF8_BOM $relative")
                continue
            }
            $passed++
        } catch {
            $issues.Add("UNREADABLE $relative : $($_.Exception.Message)")
        }
    }
} finally { $sha.Dispose() }
$schema = Join-Path $root 'GameServer/Persistence/Schema'
$ids = @(Get-ChildItem -LiteralPath $schema -File -Filter '*.sql' | ForEach-Object {
    if ($_.Name -notmatch '^(\d{3})_.+\.sql$') { throw "Invalid migration filename: $($_.Name)" }
    [int]$Matches[1]
} | Sort-Object)
if (($ids -join ',') -ne ((1..41) -join ',')) {
    $issues.Add('SCHEMA migration 001-041 sequence mismatch (check for missing, duplicate, or newer migrations)')
}
Write-Host "GS03L-R2 managed paths: $passed / $($manifest.managed_paths)"
foreach ($issue in $issues) { Write-Warning $issue }
if ($issues.Count -ne 0) {
    throw "GS03L-R2 preflight found $($issues.Count) issue(s). Nothing was modified."
}
Write-Host 'GS03L-R2 preflight passed. Static verification only; no compilation or runtime tests.'
