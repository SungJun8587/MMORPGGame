param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'NW11_manifest.json') -Raw | ConvertFrom-Json
$report = Join-Path $PSScriptRoot 'NW11_report.txt'
& {
  "Root: $Root"
  "Date: $(Get-Date -Format o)"
  Get-CimInstance Win32_Process | Where-Object { $_.Name -match 'GameViewer|Game\.(Account|Gateway|Zone)Server' } | ForEach-Object { "PROCESS: $($_.Name) PID=$($_.ProcessId) EXE=$($_.ExecutablePath) CMD=$($_.CommandLine)" }
  $maps = @(Get-ChildItem -LiteralPath $Root -Filter zone1.map.json -File -Recurse -ErrorAction SilentlyContinue)
  if (!$maps.Count) { 'NO MAP FOUND' }
  foreach ($map in $maps) {
    $data = $map.Directory.Parent.FullName
    "`nDATA ROOT: $data"
    foreach ($entry in $manifest) {
      $path = Join-Path $data $entry.Path
      if (!(Test-Path -LiteralPath $path -PathType Leaf)) { "MISSING $($entry.Path)"; continue }
      $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
      if ($hash -eq $entry.SHA256) { "OK $($entry.Path)" } else { "DIFFERENT $($entry.Path) actual=$hash expected=$($entry.SHA256)" }
    }
  }
} | Tee-Object -FilePath $report
Write-Host "Report: $report"
