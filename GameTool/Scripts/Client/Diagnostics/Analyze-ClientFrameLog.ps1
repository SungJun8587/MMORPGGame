param([string]$Path, [string]$RepositoryRoot = '', [switch]$SingleFile)
if (-not $Path) {
    if (-not $RepositoryRoot) {
        $dir = Get-Item -LiteralPath $PSScriptRoot
        while ($dir -and -not (Test-Path -LiteralPath (Join-Path $dir.FullName 'GameTool/GameTool.csproj'))) { $dir = $dir.Parent }
        if ($dir) { $RepositoryRoot = $dir.FullName }
    }
    $legacy = Join-Path $env:LOCALAPPDATA 'GameViewer/Logs'
    $folders = @($legacy)
    if ($RepositoryRoot) {
        foreach ($build in @('Release','Debug')) {
            $exe = Join-Path $RepositoryRoot "GameViewer/Bin/$build"
            foreach ($profile in @('GameViewer.json','GameViewer.Direct.json')) {
                foreach ($cfg in @((Join-Path $exe "Config/$profile"), (Join-Path $RepositoryRoot "GameViewer/Config/$profile"))) {
                    if (-not (Test-Path -LiteralPath $cfg)) { continue }
                    try {
                        $logging = (Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).Logging
                        if ($null -eq $logging -or $logging.Enabled -eq $false -or $logging.FileEnabled -eq $false -or $logging.FrameEnabled -eq $false) { continue }
                        $base = $legacy
                        if ($logging.Directory) { $base = [Environment]::ExpandEnvironmentVariables([string]$logging.Directory) }
                        if (-not [IO.Path]::IsPathRooted($base)) { $base = Join-Path $exe $base }
                        $frame = 'Frame'
                        if ($logging.FrameDirectory) { $frame = [Environment]::ExpandEnvironmentVariables([string]$logging.FrameDirectory) }
                        if (-not [IO.Path]::IsPathRooted($frame)) { $frame = Join-Path $base $frame }
                        $folders += [IO.Path]::GetFullPath($frame)
                        if ($logging.FallbackDirectory) {
                            $alternate = [Environment]::ExpandEnvironmentVariables([string]$logging.FallbackDirectory)
                            if (-not [IO.Path]::IsPathRooted($alternate)) { $alternate = Join-Path $exe $alternate }
                            $folders += [IO.Path]::GetFullPath((Join-Path $alternate 'Frame'))
                        }
                    } catch { Write-Warning "Invalid frame log settings: $cfg" }
                }
            }
        }
    }
    $latest = $folders | Select-Object -Unique | ForEach-Object {
        if (Test-Path -LiteralPath $_ -PathType Container) { Get-ChildItem -LiteralPath $_ -Filter 'frame-*.log' -File }
    } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $latest) { throw 'No frame log found.' }
    $Path = $latest.FullName
}
$selected = Get-Item -LiteralPath $Path -ErrorAction Stop
$segments = @($selected)
if (!$SingleFile -and $selected.Name -match '^(frame-\d{8}-\d{6}-\d{3}-\d+)(?:_\d{4,})?\.log$') {
    $prefix = $Matches[1]
    $pattern = '^' + [regex]::Escape($prefix) + '(?:_(\d{4,}))?\.log$'
    $segments = @(Get-ChildItem -LiteralPath $selected.DirectoryName -Filter "$prefix*.log" -File |
        Where-Object { $_.Name -match $pattern -and !( $_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        Select-Object -First 1025 | Sort-Object @{Expression={ if ($_.Name -match $pattern -and $Matches[1]) { [decimal]$Matches[1] } else { 0 } }}, Name)
    if ($segments.Count -gt 1024) { throw 'Session exceeds 1024 segments.' }
}
$keys = @{
    PACING = @('fps','low1','p95Ms','p99Ms','maxMs','tickAvgMs','paintUpdateAvgMs','queueAvgMs','over20','over33','over50','over250','skipped','uiAllocKiBPerSec','gc0','gc1','gc2')
    NETWORK = @('packets','avgMs','maxMs','budgetHits','peakQueue','peakBytes','remainingQueue','remainingBytes','connectionPeakQueue','connectionPeakBytes')
    GPU = @('samples','modelBytes','evictions','trimMs','readCalls','readBytes','readMs')
}
$counts = @{ PACING=0L; NETWORK=0L; GPU=0L }
$stats = @{}
$skipped = 0
foreach ($segment in $segments) {
    if ($segment.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked log file is not supported.' }
    # Stream one line at a time; retain only aggregate counters.
    Get-Content -LiteralPath $segment.FullName -Encoding UTF8 -ReadCount 1 | ForEach-Object {
        $line = $_
        if ($line.Length -gt 65536) { $skipped++ }
        elseif ($line -match '\b(PACING|NETWORK|GPU)\s') {
            $kind = $Matches[1]
            $counts[$kind]++
            $fields = @{}
            foreach ($m in [regex]::Matches($line, '(\w+)=([0-9]+(?:\.[0-9]+)?)')) {
                $value = 0.0
                if ([double]::TryParse($m.Groups[2].Value,[Globalization.NumberStyles]::Float,[Globalization.CultureInfo]::InvariantCulture,[ref]$value) -and ![double]::IsInfinity($value)) { $fields[$m.Groups[1].Value] = $value }
            }
            foreach ($key in $keys[$kind]) {
                if (!$fields.ContainsKey($key)) { continue }
                $id = "$kind/$key"; $v = $fields[$key]
                if (!$stats.ContainsKey($id)) { $stats[$id] = @{Count=0L;Sum=0.0;Min=$v;Max=$v} }
                $item = $stats[$id]; $item['Count']++; $item['Sum'] += $v
                $item['Min'] = [math]::Min($item['Min'],$v); $item['Max'] = [math]::Max($item['Max'],$v)
            }
        }
    }
}
Write-Host "Log: $Path | Segments: $($segments.Count) | Oversized skipped: $skipped"
foreach ($kind in @('PACING','NETWORK','GPU')) {
    Write-Host "`n$kind windows: $($counts[$kind])"
    foreach ($key in $keys[$kind]) {
        $id = "$kind/$key"
        if ($stats.ContainsKey($id)) {
            $m = $stats[$id]
            [pscustomobject]@{Metric=$key; Windows=$m['Count']; Mean=[math]::Round($m['Sum']/$m['Count'],3); Min=$m['Min']; Max=$m['Max']; Sum=$m['Sum']}
        }
    }
}
# Percentiles above summarize windows, not global frame percentiles.
