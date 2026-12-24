[CmdletBinding()]
param(
    [Parameter(Mandatory=$true, Position=0)]
    [string]$SourcePath,
    [string]$OutputPath,
    [string[]]$ExcludeFolders = @('Bin', '.vs', 'Assets', 'obj')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Get-Item -LiteralPath $SourcePath -Force
if (-not $root.PSIsContainer) { throw 'SourcePath must be a directory.' }
$prefix = $root.FullName.TrimEnd([char[]]@('\', '/')) + [IO.Path]::DirectorySeparatorChar
if (-not $OutputPath) {
    $name = '{0}({1}).zip' -f $root.Name, (Get-Date -Format 'yyyyMMdd-HHmmss')
    $OutputPath = Join-Path $PSScriptRoot $name
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $output) { throw "Output already exists: $output" }
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
$excluded = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in $ExcludeFolders) { [void]$excluded.Add($name) }
$pending = [System.Collections.Generic.Stack[System.IO.DirectoryInfo]]::new()
$pending.Push($root)
$count = 0
$archive = $null
$stream = $null
$created = $false
try {
    $stream = [IO.File]::Open($output, [IO.FileMode]::CreateNew)
    $created = $true
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true, [Text.Encoding]::UTF8)
    try {
        while ($pending.Count -gt 0) {
            $dir = $pending.Pop()
            foreach ($item in (Get-ChildItem -LiteralPath $dir.FullName -Force)) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                if ($item.PSIsContainer) {
                    if (-not $excluded.Contains($item.Name)) { $pending.Push($item) }
                    continue
                }
                if ([string]::Equals($item.FullName, $output, [StringComparison]::OrdinalIgnoreCase)) { continue }
                $entry = $item.FullName.Substring($prefix.Length).Replace('\', '/')
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $item.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
                $count++
            }
        }
    } finally { if ($archive) { $archive.Dispose() } }
} catch {
    if ($stream) { $stream.Dispose(); $stream = $null }
    if ($created) { Remove-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue }
    throw
} finally { if ($stream) { $stream.Dispose() } }
Write-Host "ZIP: $output"
Write-Host "Files: $count"
