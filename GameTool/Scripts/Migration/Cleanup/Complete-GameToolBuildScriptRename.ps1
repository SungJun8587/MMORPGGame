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
    throw "GameTool.csproj not found under $root"
}
$items = @(
    @{ Old = 'GameTool/Scripts/Build/Test-GT49-Integration.ps1'; New = 'GameTool/Scripts/Build/Test-GameToolIntegration.ps1' },
    @{ Old = 'GameTool/Scripts/Build/Test-GT50-Build.ps1'; New = 'GameTool/Scripts/Build/Test-GameToolBuild.ps1' }
)
$blocked = 0
$approved = @()
$extensions = @('.cs','.ps1','.psm1','.py','.bat','.cmd','.json','.xml','.props','.targets')
foreach ($item in $items) {
    $old = Join-Path $root $item.Old
    $new = Join-Path $root $item.New
    if (-not (Test-Path -LiteralPath $old -PathType Leaf)) {
        Write-Host "[SKIP] Already absent: $($item.Old)"
        continue
    }
    if (-not (Test-Path -LiteralPath $new -PathType Leaf)) {
        Write-Warning "[BLOCK] Missing renamed script: $($item.New)"; $blocked++; continue
    }
    $oldText = [IO.File]::ReadAllText($old).TrimStart([char]0xFEFF).Replace("`r`n", "`n").TrimEnd("`r", "`n")
    $newText = [IO.File]::ReadAllText($new).TrimStart([char]0xFEFF).Replace("`r`n", "`n").TrimEnd("`r", "`n")
    # Only the reviewed GT54D changes are allowed: root resolution and audit labels.
    $expected = $oldText
    $oldHeader = '[string]$ProjectRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))'
    $newHeader = '[string]$ProjectRoot = ' + [char]39 + [char]39
    $expected = $expected.Replace($oldHeader, $newHeader)
    $rootSetup = @'
if ([string]::IsNullOrWhiteSpace($ProjectRoot)) {
    $ProjectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
}
$ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
'@
    $expected = $expected.Replace('$ErrorActionPreference = ' + [char]39 + 'Stop' + [char]39,
        '$ErrorActionPreference = ' + [char]39 + 'Stop' + [char]39 + "`n" + $rootSetup.TrimEnd("`r", "`n"))
    $expected = $expected.Replace('GT49 integration audit:', 'GameTool integration audit:')
    $expected = $expected.Replace('[PASS] GT50 source presence, BOM and expected references.', '[PASS] GameTool source presence, BOM and expected references.')
    if ($newText -cne $expected) {
        Write-Warning "[BLOCK] Unexpected content difference: $($item.Old)"; $blocked++; continue
    }
    $oldName = [IO.Path]::GetFileName($old)
    $refs = @()
    foreach ($area in @('GameTool','Tools')) {
        $dir = Join-Path $root $area
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { continue }
        foreach ($file in (Get-ChildItem -LiteralPath $dir -File -Recurse -ErrorAction Stop)) {
            if ($extensions -notcontains $file.Extension.ToLowerInvariant()) { continue }
            if ($file.FullName -eq $old -or $file.FullName -eq $PSCommandPath) { continue }
            if ($file.FullName -match '[\\/](bin|obj|BuildLogs|__pycache__)[\\/]') { continue }
            # Historical migration scripts describe old names but are not active callers.
            if ($file.FullName -match '[\\/]Scripts[\\/]Migration[\\/]Cleanup[\\/]') { continue }
            $content = [IO.File]::ReadAllText($file.FullName)
            if ($content.Contains($oldName)) { $refs += $file.FullName }
        }
    }
    if ($refs.Count -gt 0) {
        Write-Warning "[BLOCK] Active references to $oldName : $($refs -join ', ')"; $blocked++; continue
    }
    Write-Host "[PASS] Renamed content and references verified: $oldName"
    $approved += $item
}
if ($blocked -gt 0) {
    Write-Warning "[BLOCK] $blocked item(s) need review. No originals removed."
    exit 1
}
if (-not $Apply) { Write-Host '[PASS] Audit only. Use -Apply -WhatIf before deletion.'; exit 0 }
foreach ($item in $approved) {
    $old = Join-Path $root $item.Old
    if ($PSCmdlet.ShouldProcess($old, 'Remove verified old script name')) {
        Remove-Item -LiteralPath $old -ErrorAction Stop
        Write-Host "[REMOVED] $($item.Old)"
    }
}
Write-Host '[PASS] Rename cleanup complete.'
