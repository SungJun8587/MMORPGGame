[CmdletBinding()]
param(
    [Parameter(Mandatory=$true, Position=0)]
    [string]$SourcePath,
    [string]$OutputPath,
    [string[]]$ExcludeFolders = @('Bin', '.vs', 'Assets', 'obj'),
    [switch]$RootFilesOnly,
    [string[]]$IncludeExtensions = @(),
    [string]$ArchiveNamePrefix
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Get-Item -LiteralPath $SourcePath -Force
if (-not $root.PSIsContainer) { throw 'SourcePath must be a directory.' }
$prefix = $root.FullName.TrimEnd([char[]]@('\', '/')) + [IO.Path]::DirectorySeparatorChar
if (-not $OutputPath) {
    if (-not $ArchiveNamePrefix) { $ArchiveNamePrefix = $root.Name }
    if ($ArchiveNamePrefix.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $ArchiveNamePrefix -in @('.', '..')) {
        throw 'Invalid archive name prefix.'
    }
    $name = '{0}({1}).zip' -f $ArchiveNamePrefix, (Get-Date -Format 'yyyyMMdd-HHmmss')
    $OutputPath = Join-Path $PSScriptRoot $name
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $output) { throw "Output already exists: $output" }
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
$excluded = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in $ExcludeFolders) { [void]$excluded.Add($name) }
$extensions = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($ext in $IncludeExtensions) {
    if ($ext -notmatch '^\.[A-Za-z0-9]+$') { throw "Invalid extension filter: $ext" }
    [void]$extensions.Add($ext)
}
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
                    if (-not $RootFilesOnly -and -not $excluded.Contains($item.Name)) { $pending.Push($item) }
                    continue
                }
                if ($extensions.Count -gt 0 -and -not $extensions.Contains($item.Extension)) { continue }
                if ([string]::Equals($item.FullName, $output, [StringComparison]::OrdinalIgnoreCase)) { continue }
                $entry = $item.FullName.Substring($prefix.Length).Replace('\', '/')
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $item.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
                $count++
            }
        }
        if ($count -eq 0 -and ($RootFilesOnly -or $extensions.Count -gt 0)) { throw 'No matching files to compress.' }
    } finally { if ($archive) { $archive.Dispose() } }
} catch {
    if ($stream) { $stream.Dispose(); $stream = $null }
    if ($created) { Remove-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue }
    throw
} finally { if ($stream) { $stream.Dispose() } }
Write-Host "ZIP: $output"
Write-Host "Files: $count"
