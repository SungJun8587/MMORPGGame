[CmdletBinding()]
param(
    [string]$RepositoryRoot = '',
    [switch]$RunGatewayTests,
    [switch]$RunBuild,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..\..'))
}
$RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
$gameTool = Join-Path $RepositoryRoot 'GameTool'
if (-not (Test-Path -LiteralPath (Join-Path $gameTool 'GameTool.csproj') -PathType Leaf)) {
    throw "GameTool.csproj not found under: $gameTool"
}
$issues = New-Object 'System.Collections.Generic.List[string]'
$required = @(
    'GameTool/App/ServerManagerDialog.cs',
    'GameTool/App/GatewayFailoverAuditDialog.cs',
    'GameTool/App/ServerPackageManagerDialog.cs',
    'GameTool/App/PatchReleaseManagerDialog.cs',
    'GameTool/Scripts/Server/Diagnostics/Gateway/inspect_gateway_failover_state.py',
    'GameTool/Scripts/Server/Diagnostics/Gateway/Test-GatewayFailoverReport.py',
    'GameTool/Scripts/Server/Deployment/Publish-GameServer.ps1',
    'GameTool/Scripts/Client/Deployment/Patch/create_patch_release.py',
    'GameTool/Scripts/Client/Deployment/Patch/Reissue-PatchRelease.py',
    'GameTool/Scripts/Client/Deployment/Patch/Verify-LauncherPackage.py',
    'GameTool/Scripts/Client/Deployment/Patch/Verify-ServerPackage.py',
    'GameTool/Scripts/Tool/Tests/Test-GameToolIntegration.ps1',
    'GameTool/Scripts/Tool/Tests/Test-GameToolBuild.ps1'
)
foreach ($relative in $required) {
    $full = Join-Path $RepositoryRoot ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        $issues.Add("Missing: $relative")
        continue
    }
    if ($relative.EndsWith('.cs', [StringComparison]::OrdinalIgnoreCase)) {
        $bytes = [IO.File]::ReadAllBytes($full)
        if ($bytes.Length -lt 3 -or $bytes[0] -ne 239 -or $bytes[1] -ne 187 -or $bytes[2] -ne 191) {
            $issues.Add("UTF-8 BOM missing: $relative")
        }
    }
}
$expectedSymbols = @{
    'GameTool/App/ServerManagerDialog.cs' = @('GatewayFailoverAuditDialog', 'ServerPackageManagerDialog')
    'GameTool/App/ServerPackageManagerDialog.cs' = @('Publish-GameServer.ps1', 'Verify-ServerPackage.py')
    'GameTool/App/GatewayFailoverAuditDialog.cs' = @('inspect_gateway_failover_state.py')
    'GameTool/App/PatchReleaseManagerDialog.cs' = @('create_patch_release.py', 'Reissue-PatchRelease.py')
}
foreach ($relative in $expectedSymbols.Keys) {
    $full = Join-Path $RepositoryRoot ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    $body = [IO.File]::ReadAllText($full)
    foreach ($symbol in $expectedSymbols[$relative]) {
        if (-not $body.Contains($symbol)) { $issues.Add("Missing integration reference '$symbol': $relative") }
    }
}
# Exclude one-time migration scripts: they intentionally document historical Tools paths.
$activeFiles = @(Get-ChildItem -LiteralPath (Join-Path $RepositoryRoot 'GameTool') -Recurse -File -ErrorAction Stop |
    Where-Object {
        $_.Extension -in @('.cs', '.ps1', '.psm1', '.py', '.bat', '.cmd') -and
        -not [string]::Equals($_.FullName, $PSCommandPath, [StringComparison]::OrdinalIgnoreCase) -and
        $_.FullName -notmatch '[\\/](bin|obj|BuildLogs|__pycache__)[\\/]' -and
        $_.FullName -notmatch '[\\/]Scripts[\\/]Migration[\\/]Cleanup[\\/]'
    })
$oldReferences = @('Tools/create_patch_release.py', 'Tools/Reissue-PatchRelease.py', 'Tools/Verify-LauncherPackage.py', 'Tools/Verify-ServerPackage.py', 'Tools/inspect_gateway_failover_state.py')
foreach ($file in $activeFiles) {
    $body = [IO.File]::ReadAllText($file.FullName).Replace('\\', '/')
    foreach ($old in $oldReferences) {
        if ($body.Contains($old)) {
            $issues.Add("Legacy path '$old' in $($file.FullName.Substring($RepositoryRoot.Length + 1))")
        }
    }
}
Write-Host "[INFO] Checked $($required.Count) required files and $($activeFiles.Count) active source files."
if ($issues.Count -gt 0) {
    foreach ($issue in $issues) { Write-Host "[FAIL] $issue" -ForegroundColor Red }
    Write-Host "[FAIL] $($issues.Count) static audit issue(s)." -ForegroundColor Red
    exit 1
}
Write-Host '[PASS] GT55 operational integration static audit.' -ForegroundColor Green
if ($RunGatewayTests) {
    $python = Get-Command python -ErrorAction SilentlyContinue
    if ($null -eq $python) { throw 'python not found on PATH.' }
    $testFile = Join-Path $gameTool 'Scripts/Server/Diagnostics/Gateway/Test-GatewayFailoverReport.py'
    & python $testFile
    if ($LASTEXITCODE -ne 0) { throw "Gateway tests failed (exit code $LASTEXITCODE)." }
    Write-Host '[PASS] Gateway diagnostic Python tests.' -ForegroundColor Green
}
if ($RunBuild) {
    $buildScript = Join-Path $gameTool 'Scripts/Tool/Tests/Test-GameToolBuild.ps1'
    & $buildScript -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw "GameTool build check failed (exit code $LASTEXITCODE)." }
    Write-Host '[PASS] GameTool build check.' -ForegroundColor Green
}
Write-Host 'Note: Static checks do not prove server deployment or database connectivity.'
