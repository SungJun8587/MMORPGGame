param([string]$Path)
if (-not $Path) {
    $latest = Get-ChildItem "$env:LOCALAPPDATA\GameViewer\Logs" -Filter 'frame-*.log' -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $latest) { throw 'No frame log found.' }
    $Path = $latest.FullName
}
$rows = foreach ($line in Get-Content -LiteralPath $Path) {
    if ($line -match '\b(PACING|NETWORK|GPU)\s') {
        $kind = $Matches[1]; $r = [ordered]@{Kind=$kind}
        foreach ($m in [regex]::Matches($line, '(\w+)=([0-9]+(?:\.[0-9]+)?)')) {
            $r[$m.Groups[1].Value] = [double]::Parse($m.Groups[2].Value, [Globalization.CultureInfo]::InvariantCulture)
        }
        [pscustomobject]$r
    }
}
Write-Host "Log: $Path"
foreach ($kind in @('PACING','NETWORK','GPU')) {
    $group = @($rows | Where-Object Kind -eq $kind)
    Write-Host "`n$kind windows: $($group.Count)"
    if (!$group.Count) { continue }
    $keys = if ($kind -eq 'PACING') { @('fps','low1','p95Ms','p99Ms','maxMs','tickAvgMs','paintUpdateAvgMs','queueAvgMs','over20','over33','over50','over250','skipped','uiAllocKiBPerSec','gc0','gc1','gc2') } elseif ($kind -eq 'NETWORK') { @('packets','avgMs','maxMs','budgetHits','peakQueue','peakBytes','remainingQueue','remainingBytes','connectionPeakQueue','connectionPeakBytes') } else { @('samples','modelBytes','evictions','trimMs','readCalls','readBytes','readMs') }
    foreach ($key in $keys) {
        $values = @($group | ForEach-Object { if ($null -ne $_.$key) { $_.$key } })
        if ($values.Count) {
            $m = $values | Measure-Object -Average -Minimum -Maximum -Sum
            [pscustomobject]@{Metric=$key; Windows=$values.Count; Mean=[math]::Round($m.Average,3); Min=$m.Minimum; Max=$m.Maximum; Sum=$m.Sum}
        }
    }
}
# Percentiles above summarize windows, not global frame percentiles.
