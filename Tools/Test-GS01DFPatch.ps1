[CmdletBinding()]
param(
    [ValidateSet("Before","After")][string]$Mode = "After",
    [string]$TargetRoot = "",
    [string]$ReportPath = "",
    [string]$GatewayConfigPath = ""
)

$ErrorActionPreference = "Stop"
$patchRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($TargetRoot)) { $TargetRoot = $patchRoot }
$TargetRoot = (Resolve-Path -LiteralPath $TargetRoot).Path
if (-not (Test-Path -LiteralPath $TargetRoot -PathType Container)) { throw "TargetRoot must be an existing directory." }
$manifestPath = Join-Path $patchRoot "Docs/GS01D_F_Manifest.json"
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.Format -ne "GS01DF-1" -or $manifest.Base -ne "GS01C-H" -or
    @($manifest.Files).Count -ne [int]$manifest.FileCount -or [int]$manifest.FileCount -lt 44) {
    throw "Invalid GS01DF manifest."
}

$results = [System.Collections.Generic.List[object]]::new()
$issues = [System.Collections.Generic.List[object]]::new()
$seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$newFiles = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
function Add-Issue([string]$Severity,[string]$Kind,[string]$Path,[string]$Detail) {
    $issues.Add([pscustomobject][ordered]@{ Severity=$Severity; Kind=$Kind; Path=$Path; Detail=$Detail })
}
function Relative-File([string]$Path) {
    if ($Path -notmatch '^(Docs|Tools|GameServer|Library)/[A-Za-z0-9_./-]+$' -or
        ($Path -split '/') -contains '..' -or ($Path -split '/') -contains '.' -or $Path.Contains('//')) {
        throw "Invalid relative manifest path."
    }
    return Join-Path $TargetRoot $Path
}
function Get-Hash([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Add-FileResult($Entry,[string]$Status,[string]$Hash) {
    $results.Add([pscustomobject][ordered]@{
        Path=$Entry.Path; Status=$Status; ExpectedSha256=$Entry.Sha256; ActualSha256=$Hash; FinalStage=$Entry.FinalStage
    })
}

foreach ($entry in $manifest.Files) {
    $path = Relative-File $entry.Path
    if (-not $seen.Add([string]$entry.Path) -or $entry.Sha256 -notmatch '^[a-f0-9]{64}$') {
        throw "Duplicate path or invalid hash in manifest."
    }
    if ($Mode -eq "Before") {
        # Verify the extracted distribution before recommending an overlay.
        $source = Join-Path $patchRoot $entry.Path
        try {
            if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or
                (Get-Hash $source) -ne $entry.Sha256 -or
                (Get-Item -LiteralPath $source).Length -ne [long]$entry.Bytes) {
                Add-Issue "Error" "DistributionMismatch" $entry.Path "Extracted patch file does not match manifest."
            }
        } catch { Add-Issue "Error" "DistributionUnreadable" $entry.Path "Cannot verify extracted patch file." }
    }
    $wasNew = [string]::IsNullOrWhiteSpace([string]$entry.BaselineSha256)
    if ($wasNew) { [void]$newFiles.Add([string]$entry.Path) }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        if (Test-Path -LiteralPath $path) {
            Add-FileResult $entry "TypeConflict" ""
            Add-Issue "Error" "FileConflict" $entry.Path "Expected a file, found another filesystem object."
        } elseif ($Mode -eq "Before" -and $wasNew) {
            Add-FileResult $entry "NewFile" ""
        } else {
            Add-FileResult $entry "Missing" ""
            Add-Issue "Error" "MissingFile" $entry.Path "Required file is missing."
        }
        continue
    }
    try { $hash = Get-Hash $path } catch {
        Add-FileResult $entry "Unreadable" ""
        Add-Issue "Error" "UnreadableFile" $entry.Path "Unable to read file hash."
        continue
    }
    if ($hash -eq $entry.Sha256 -and (Get-Item -LiteralPath $path).Length -eq [long]$entry.Bytes) {
        Add-FileResult $entry "Current" $hash
    } elseif ($Mode -eq "Before" -and
        (($hash -eq $entry.BaselineSha256) -or (@($entry.Versions | Where-Object { $_.Sha256 -eq $hash }).Count -gt 0))) {
        Add-FileResult $entry "KnownPrior" $hash
    } else {
        Add-FileResult $entry "Modified" $hash
        Add-Issue "Error" "HashMismatch" $entry.Path "File differs from permitted bytes; review local changes before overwriting."
    }
}

# C-H prerequisite markers are not overwritten by this ZIP. Local differences
# are reported, not silently reverted. Existence and references are mandatory.
foreach ($item in $manifest.Prerequisites) {
    # SharedPackages.props is the single explicit root-level prerequisite.
    $path = if ($item.Path -eq "SharedPackages.props") { Join-Path $TargetRoot $item.Path } else { Relative-File $item.Path }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        Add-Issue "Error" "MissingPrerequisite" $item.Path "Required C-H baseline component is missing."
        continue
    }
    try {
        if ((Get-Hash $path) -ne $item.Sha256) {
            Add-Issue "Warning" "PrerequisiteChanged" $item.Path "Present but differs from reviewed C-H baseline; build verification is required."
        }
    } catch { Add-Issue "Error" "UnreadablePrerequisite" $item.Path "Unable to read prerequisite." }
}

# Validate the literal project references from the reviewed project inventory,
# including references conditional on build options. No MSBuild evaluation is
# attempted here; the real build stage handles dynamic properties/conditions.
foreach ($relative in $manifest.Projects) {
    $path = Relative-File $relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        if ($Mode -eq "Before" -and $newFiles.Contains([string]$relative)) { continue }
        Add-Issue "Error" "MissingProject" $relative "Project file is missing."
        continue
    }
    try {
        [xml]$xml = Get-Content -LiteralPath $path -Raw
        foreach ($ref in $xml.SelectNodes("//*[local-name()='ProjectReference']")) {
            $include = $ref.GetAttribute("Include")
            if ([string]::IsNullOrWhiteSpace($include)) { continue }
            if ($include -match '[$%]\(|[*?]') {
                Add-Issue "Warning" "DynamicReference" $relative "A dynamic ProjectReference requires MSBuild evaluation."
                continue
            }
            $refPath = if ([IO.Path]::IsPathRooted($include)) { $include } else {
                Join-Path (Split-Path -Parent $path) ($include.Replace('\','/'))
            }
            if (-not (Test-Path -LiteralPath $refPath -PathType Leaf)) {
                Add-Issue "Error" "MissingReference" $relative ("Missing literal reference: " + $include)
            }
        }
    } catch { Add-Issue "Error" "ProjectXml" $relative "Project XML or reference path cannot be parsed." }
}

foreach ($relative in $manifest.Solutions) {
    $path = Relative-File $relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        Add-Issue "Error" "MissingSolution" $relative "Solution file is missing."
        continue
    }
    foreach ($line in (Get-Content -LiteralPath $path)) {
        if ($line -match '^Project\("[^"]+"\)\s*=\s*"[^"]+",\s*"([^"]+\.csproj)"') {
            $include = $Matches[1]
            $refPath = if ([IO.Path]::IsPathRooted($include)) { $include } else {
                Join-Path (Split-Path -Parent $path) ($include.Replace('\','/'))
            }
            if (-not (Test-Path -LiteralPath $refPath -PathType Leaf)) {
                Add-Issue "Error" "MissingSolutionProject" $relative ("Missing solution project: " + $include)
            }
        }
    }
}
# Check migration sequence on disk, not whether migrations are applied to DB.
$schemaRel = "GameServer/Persistence/Schema"
$schema = Join-Path $TargetRoot $schemaRel
if (-not (Test-Path -LiteralPath $schema -PathType Container)) {
    Add-Issue "Error" "MissingSchema" $schemaRel "Schema directory missing."
} else {
    $migrationIds = @{}
    foreach ($file in (Get-ChildItem -LiteralPath $schema -File -Filter "*.sql")) {
        if ($file.Name -match '^(\d+)_.*\.sql$') {
            $id = [int]$Matches[1]
            if ($migrationIds.ContainsKey($id)) {
                Add-Issue "Error" "DuplicateMigration" $schemaRel ("Duplicate migration number: " + $id)
            } else { $migrationIds[$id] = $file.Name }
        }
    }
    $requiredLast = if ($Mode -eq "Before") { 39 } else { 41 }
    for ($i=1; $i -le $requiredLast; $i++) {
        if (-not $migrationIds.ContainsKey($i)) {
            Add-Issue "Error" "MissingMigration" $schemaRel ("Missing migration number: " + $i)
        }
    }
}

# Optional read-only config screening. Never return path values, DB connection
# strings, secrets, or raw JSON. This is not a runtime readiness check.
$configSummary = $null
if (-not [string]::IsNullOrWhiteSpace($GatewayConfigPath)) {
    try {
        $cfg = Get-Content -LiteralPath $GatewayConfigPath -Raw | ConvertFrom-Json
        if ($cfg -isnot [pscustomobject]) { throw "Invalid config." }
        $journalEnabled = -not [string]::IsNullOrWhiteSpace([string]$cfg.PlayerJournalPath)
        $dbConfigured = -not [string]::IsNullOrWhiteSpace([string]$cfg.GameDB)
        $schemaConfigured = -not [string]::IsNullOrWhiteSpace([string]$cfg.SchemaDir)
        $limits = @(
            @("JournalResetThresholdBytes",0,8388608,1048576),
            @("JournalRecoveryReceiptBatchSize",1,128,64),
            @("JournalSaveQueueCapacity",1,1000000,256),
            @("MemorySaveMaxPending",1,1000000,8192)
        )
        $numeric = [ordered]@{}
        foreach ($limit in $limits) {
            $key = [string]$limit[0]
            $property = $cfg.PSObject.Properties[$key]
            [long]$number = 0
            if ($null -eq $property) { $numeric[$key] = [long]$limit[3] }
            elseif (-not [long]::TryParse([string]$property.Value,[ref]$number) -or
                $number -lt [long]$limit[1] -or $number -gt [long]$limit[2]) {
                Add-Issue "Error" "ConfigRange" "GatewayConfig" ("Invalid integer range: " + $key)
            } else { $numeric[$key] = $number }
        }
        $configSummary = [ordered]@{
            JournalEnabled=$journalEnabled; MySqlConfigured=$dbConfigured;
            AutomaticMigrationConfigured=$schemaConfigured; NumericOptions=$numeric
        }
        if ($journalEnabled -and -not $dbConfigured) {
            Add-Issue "Error" "ConfigStorage" "GatewayConfig" "Journal enabled without a configured MySQL store."
        }
        if ($dbConfigured -and -not $schemaConfigured) {
            Add-Issue "Warning" "ConfigMigration" "GatewayConfig" "Automatic migration not configured; verify schema 040 and 041 manually."
        }
        if (-not $journalEnabled) {
            Add-Issue "Warning" "ConfigJournalDisabled" "GatewayConfig" "Journal is not enabled by this config; memory queue is not durable."
        }
    } catch {
        Add-Issue "Error" "ConfigRead" "GatewayConfig" "Could not parse JSON config. Raw content was not logged."
    }
}

$errors = @($issues | Where-Object { $_.Severity -eq "Error" }).Count
$warnings = @($issues | Where-Object { $_.Severity -eq "Warning" }).Count
$summary = [ordered]@{
    Status= $(if ($errors -eq 0) { "Passed" } else { "Failed" })
    Mode=$Mode; TargetRoot=$TargetRoot; FilesChecked=$results.Count
    Current= @($results | Where-Object { $_.Status -eq "Current" }).Count
    KnownPrior= @($results | Where-Object { $_.Status -eq "KnownPrior" }).Count
    NewFile= @($results | Where-Object { $_.Status -eq "NewFile" }).Count
    ErrorCount=$errors; WarningCount=$warnings; GatewayConfig=$configSummary
    Files=$results.ToArray(); Issues=$issues.ToArray()
    Scope="Static only; no files changed, no migration applied, no DB connection or journal opened."
}
if (-not [string]::IsNullOrWhiteSpace($ReportPath)) {
    $full = [IO.Path]::GetFullPath($ReportPath)
    if ([IO.Path]::GetExtension($full) -ne ".json") { throw "ReportPath must be a new .json file." }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($summary | ConvertTo-Json -Depth 10))
    $stream = [IO.File]::Open($full,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush() } finally { $stream.Dispose() }
}
foreach ($issue in $issues) { Write-Host ("[{0}] {1}: {2} - {3}" -f $issue.Severity,$issue.Kind,$issue.Path,$issue.Detail) }
Write-Host ("GS01DF {0}: {1}, files={2}, errors={3}, warnings={4}" -f $Mode,$summary.Status,$results.Count,$errors,$warnings)
if ($errors -ne 0) { throw "GS01DF static verification failed. Review issues before applying or building." }
