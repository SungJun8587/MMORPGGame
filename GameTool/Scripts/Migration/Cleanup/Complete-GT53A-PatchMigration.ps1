[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='High')]
param([string]$RepositoryRoot = '', [switch]$Apply)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..'))
}
$root = [IO.Path]::GetFullPath($RepositoryRoot)
if (-not (Test-Path -LiteralPath (Join-Path $root 'GameTool/GameTool.csproj') -PathType Leaf)) { throw "Invalid repository root: $root" }
$names = @('PatchRelease.py','Reissue-PatchRelease.py','Verify-LauncherPackage.py','Verify-ServerPackage.py')
$blocked = 0
foreach ($name in $names) {
    $old = Join-Path $root "Tools/$name"
    $new = Join-Path $root "GameTool/Scripts/Deployment/Patch/$name"
    if (-not (Test-Path -LiteralPath $old -PathType Leaf)) { Write-Host "[SKIP] Absent: Tools/$name"; continue }
    if (-not (Test-Path -LiteralPath $new -PathType Leaf)) { Write-Warning "[BLOCK] Missing destination: $name"; $blocked++; continue }
    $oldHash = (Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash
    $newHash = (Get-FileHash -LiteralPath $new -Algorithm SHA256).Hash
    if ($oldHash -ne $newHash) {
        Write-Warning "[REVIEW] Changed content: $name. Preserve legacy original until reviewed."
        $blocked++; continue
    }
    $references = @()
    foreach ($folder in @('GameTool','Tools')) {
        $scan = Join-Path $root $folder
        if (-not (Test-Path -LiteralPath $scan -PathType Container)) { continue }
        foreach ($file in (Get-ChildItem -LiteralPath $scan -Recurse -File)) {
            if (@('.cs','.py','.ps1','.bat','.cmd','.json','.xml','.props','.targets') -notcontains $file.Extension.ToLowerInvariant()) { continue }
            if ($file.FullName -eq $old -or $file.FullName -eq $PSCommandPath -or $file.FullName -match '[\\/](bin|obj|__pycache__|Migration)[\\/]') { continue }
            $content = [IO.File]::ReadAllText($file.FullName)
            if ($content.Contains("Tools/$name") -or $content.Contains("Tools\$name")) { $references += $file.FullName }
        }
    }
    if ($references.Count -gt 0) { Write-Warning "[BLOCK] Active references to Tools/$name : $($references -join ', ')"; $blocked++; continue }
    Write-Host "[PASS] Exact SHA-256 match and no active old-path references: $name"
    if ($Apply -and $PSCmdlet.ShouldProcess($old,'Remove identical migrated source')) {
        Remove-Item -LiteralPath $old -Force
        Write-Host "[REMOVED] Tools/$name"
    }
}
if ($blocked -gt 0) { Write-Warning "GT53A: $blocked file(s) require review; none of those files were deleted." }
else { Write-Host '[PASS] GT53A audit complete.' }
