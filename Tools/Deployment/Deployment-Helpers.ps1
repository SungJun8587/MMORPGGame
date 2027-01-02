# Shared deployment paths. No recovery or credential relocation.
$script:DeploymentSettingsDirectory = $PSScriptRoot
function Get-DeploymentPaths {
    $settingsFile = Join-Path $script:DeploymentSettingsDirectory 'DeploymentSettings.json'
    $repo = [IO.Path]::GetFullPath((Join-Path $script:DeploymentSettingsDirectory '../..'))
    $s = Get-Content -LiteralPath $settingsFile -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($s.SchemaVersion -ne 1) { throw 'Unsupported DeploymentSettings schema.' }
    function Resolve-DeploymentPath([string]$base,[string]$value) {
        if ([string]::IsNullOrWhiteSpace($value)) { throw 'Empty deployment path.' }
        $value = [Environment]::ExpandEnvironmentVariables($value)
        if ($value -match '%[^%]+%') { throw 'Unresolved environment variable in deployment path.' }
        if (![IO.Path]::IsPathRooted($value)) { $value = Join-Path $base $value }
        $full = [IO.Path]::GetFullPath($value).TrimEnd('\','/')
        if ($full -eq [IO.Path]::GetPathRoot($full).TrimEnd('\','/')) { throw 'Drive root is not a deployment directory.' }
        $cursor = $full
        while ($cursor) {
            if (Test-Path -LiteralPath $cursor) {
                $item = Get-Item -LiteralPath $cursor -Force
                if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unsafe deployment path: $cursor" }
            }
            $parent = Split-Path -Parent $cursor
            if (!$parent -or $parent -eq $cursor) { break }
            $cursor = $parent
        }
        $full
    }
    $local = Resolve-DeploymentPath $repo $s.Local.RootDirectory
    $docker = Resolve-DeploymentPath $repo $s.Docker.RootDirectory
    $paths = [ordered]@{
        Packages = Resolve-DeploymentPath $local $s.Local.PackagesDirectory
        Runtime = Resolve-DeploymentPath $docker $s.Docker.RuntimeConfigDirectory
        Collectors = Resolve-DeploymentPath $docker $s.Docker.CollectorsConfigDirectory
        Review = Resolve-DeploymentPath $docker $s.Docker.ReviewConfigDirectory
        Publish = Resolve-DeploymentPath $docker $s.Docker.PublishDirectory
    }
    $protected = @($repo, ([IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'MMORPGGame/DockerStack'))))
    $all = @($paths.Values)
    foreach ($a in $all) {
        foreach ($b in $protected) {
            if ($a -ieq $b -or $a.StartsWith($b+'\',[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a+'\',[StringComparison]::OrdinalIgnoreCase)) { throw "Deployment path overlaps protected directory: $a" }
        }
        foreach ($b in $all) {
            if ($a -cne $b -and ($a.StartsWith($b+'\',[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a+'\',[StringComparison]::OrdinalIgnoreCase))) { throw 'Overlapping deployment directories.' }
        }
    }
    if (@($all | Sort-Object -Unique).Count -ne $all.Count) { throw 'Duplicate deployment directories.' }
    if ($s.Docker.CleanupReviewAfterValidation -isnot [bool]) { throw 'CleanupReviewAfterValidation must be boolean.' }
    $paths.CleanupReview = $s.Docker.CleanupReviewAfterValidation
    [pscustomobject]$paths
}
