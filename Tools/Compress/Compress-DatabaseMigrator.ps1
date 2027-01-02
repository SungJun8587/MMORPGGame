param([string]$Root=(Join-Path $PSScriptRoot '../..'))
$ErrorActionPreference = 'Stop'
$stage = $null
$tempZip = $null
try {
    $source = (Resolve-Path -LiteralPath (Join-Path $Root 'DatabaseMigrator')).Path
    foreach ($name in @('DatabaseMigrator.csproj','Program.cs','Plan.cs','Provisioner.cs','Config\DatabaseMigrationPlan.json','Schema\Global','Schema\Game','Schema\ManagedGame')) {
        if (!(Test-Path -LiteralPath (Join-Path $source $name))) { throw "Missing required source: $name" }
    }
    $stage = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
    New-Item -ItemType Directory -Path $stage | Out-Null
    $excluded = @('bin','obj','.vs','.git','Assets','Backup','Backups','Runtime','Logs','Secrets','TestResults','packages','node_modules')
    function Copy-SourceTree([string]$directory, [string]$relative) {
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            $rel = if ($relative) { Join-Path $relative $item.Name } else { $item.Name }
            if ($item.PSIsContainer) {
                if ($excluded -notcontains $item.Name) { Copy-SourceTree $item.FullName $rel }
                continue
            }
            if ($item.Name -match '(?i)(secret|credential|password|\.bak\b|\.local\b|\.user$)') { continue }
            $include = $item.Extension -in @('.cs','.csproj','.sln','.slnx','.props','.targets','.md') -or $item.Name -eq '.gitignore'
            if ($rel -like 'Schema\*' -and $item.Extension -eq '.sql') { $include = $true }
            if ($rel -eq 'Config\DatabaseMigrationPlan.json') { $include = $true }
            if (!$include) { continue }
            $dest = Join-Path $stage $rel
            New-Item -ItemType Directory -Path (Split-Path -Parent $dest) -Force | Out-Null
            Copy-Item -LiteralPath $item.FullName -Destination $dest
        }
    }
    Copy-SourceTree $source ''
    foreach ($name in @('README.md','.gitignore','DatabaseMigrator.sln')) {
        if (!(Test-Path -LiteralPath (Join-Path $source $name))) { Write-Host "[SKIP] Optional source not found: $name" -ForegroundColor Yellow }
    }
    foreach ($dir in @('Global','Game','ManagedGame')) {
        $sql = @(Get-ChildItem -LiteralPath (Join-Path $stage "Schema\$dir") -Recurse -File -Filter '*.sql')
        if ($sql.Count -eq 0) { throw "No SQL files in Schema/$dir" }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $out = Join-Path $PSScriptRoot ('DatabaseMigrator({0}).zip' -f (Get-Date -Format yyyyMMdd-HHmmss))
    if (Test-Path -LiteralPath $out) { throw "Output already exists: $out" }
    $tempZip = "$out.$([guid]::NewGuid().ToString('N')).tmp"
    [IO.Compression.ZipFile]::CreateFromDirectory($stage,$tempZip)
    Move-Item -LiteralPath $tempZip -Destination $out
    Write-Host "[OK] $out" -ForegroundColor Green
    exit 0
} catch {
    Write-Host "[FAILED] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
} finally {
    if ($stage -and (Test-Path -LiteralPath $stage)) { Remove-Item -LiteralPath $stage -Recurse -Force }
    if ($tempZip -and (Test-Path -LiteralPath $tempZip)) { Remove-Item -LiteralPath $tempZip -Force }
}
