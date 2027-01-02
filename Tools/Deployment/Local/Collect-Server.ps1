[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)]
    [ValidateSet('AccountServer','GatewayServer','PatchServer','ZoneServer','XlsxConverter')]
    [string]$Server,
    [string]$OutputRoot,
    [string]$SourceDirectory,
    [string]$GameDataDirectory
)
$ErrorActionPreference = 'Stop'
try {
    $deploymentDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $repoRoot = [IO.Path]::GetFullPath((Join-Path $deploymentDir '..\..\..'))
    $serverRoot = Join-Path $repoRoot 'GameServer'
    $releaseRoot = Join-Path $serverRoot 'Bin\Release'
    $converterRelease = Join-Path $repoRoot 'XlsxConverter\Bin\Release'
    $exeNames = @{
        AccountServer = @('Game.AccountServer.exe','AccountServer.exe')
        GatewayServer = @('Game.GatewayServer.exe','GatewayServer.exe')
        PatchServer = @('Game.PatchServer.exe','PatchServer.exe')
        ZoneServer = @('Game.ZoneServer.exe','ZoneServer.exe')
        XlsxConverter = @('XlsxConverter.exe','Game.XlsxConverter.exe')
    }
    $candidatePaths = @()
    if (-not [string]::IsNullOrWhiteSpace($SourceDirectory)) {
        $candidatePaths = @([IO.Path]::GetFullPath($SourceDirectory))
    } elseif ($Server -eq 'XlsxConverter') {
        # The converter is independent of GameServer; never collect its stale server output.
        $candidatePaths = @($converterRelease)
        if (Test-Path -LiteralPath $converterRelease -PathType Container) {
            $candidatePaths += @(Get-ChildItem -LiteralPath $converterRelease -Directory |
                Where-Object { $_.Name -match '^net\d' } |
                ForEach-Object { $_.FullName; (Join-Path $_.FullName 'publish') })
        }
    } else {
        # Each candidate must be a dedicated output directory, never the shared Release root.
        $projectNames = @($Server, ('Game.' + $Server))
        foreach ($p in $projectNames) {
            $candidatePaths += (Join-Path $releaseRoot $p)
            $candidatePaths += (Join-Path $serverRoot (Join-Path $p 'Bin\Release'))
            $candidatePaths += (Join-Path $serverRoot (Join-Path $p 'bin\Release'))
        }
        foreach ($base in @($releaseRoot) + @($projectNames | ForEach-Object { Join-Path $serverRoot (Join-Path $_ 'bin\Release') })) {
            if (Test-Path -LiteralPath $base -PathType Container) {
                $candidatePaths += @(Get-ChildItem -LiteralPath $base -Directory -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -match '^net\d' } |
                    ForEach-Object { $_.FullName; (Join-Path $_.FullName 'publish') })
            }
        }
    }
    # A shared flat Release directory is supported as a fallback. Shared DLLs are
    # retained, while entry-point files belonging to other roles are excluded.
    if ($Server -ne 'XlsxConverter' -and [string]::IsNullOrWhiteSpace($SourceDirectory) -and (Test-Path -LiteralPath $releaseRoot -PathType Container)) {
        $candidatePaths += $releaseRoot
    }
    $valid = @()
    foreach ($path in ($candidatePaths | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $path -PathType Container)) { continue }
        $found = @($exeNames[$Server] | Where-Object { Test-Path -LiteralPath (Join-Path $path $_) -PathType Leaf })
        if ($found.Count -gt 0) { $valid += $path }
    }
    if ($valid.Count -eq 0) {
        if ($Server -eq 'XlsxConverter') {
            throw "XlsxConverter Release output not found. Build XlsxConverter\XlsxConverter.csproj -c Release. Checked: $($candidatePaths -join '; ')"
        }
        throw "Release output not found for $Server. Expected executable: $($exeNames[$Server] -join ', '). Use -SourceDirectory to specify its own output folder. Shared flat GameServer\Bin\Release is supported when the executable exists."
    }
    # Prefer a dedicated directory when both dedicated and shared outputs exist.
    $dedicated = @($valid | Where-Object { [IO.Path]::GetFullPath($_).TrimEnd('\','/') -ine [IO.Path]::GetFullPath($releaseRoot).TrimEnd('\','/') })
    if ($dedicated.Count -gt 0) { $valid = $dedicated }
    if ($valid.Count -gt 1) {
        throw "Multiple possible outputs for ${Server}: $($valid -join '; '). Supply -SourceDirectory explicitly to avoid packaging the wrong build."
    }
    $source = $valid[0]
    $isShared = ([IO.Path]::GetFullPath($source).TrimEnd('\','/') -ieq [IO.Path]::GetFullPath($releaseRoot).TrimEnd('\','/'))
    # Only filter other entry points for the shared Release folder. Dependencies
    # are not guessed or deleted; shared DLLs remain in the package.
    $otherEntryStems = @()
    if ($isShared) {
        foreach ($role in $exeNames.Keys) {
            if ($role -eq $Server) { continue }
            foreach ($exe in $exeNames[$role]) {
                $otherEntryStems += [IO.Path]::GetFileNameWithoutExtension($exe)
            }
        }
        Write-Warning 'Shared GameServer\Bin\Release detected. Other server entry points will be excluded; shared DLLs and configuration files remain. Review package before production deployment.'
    }
    if ([string]::IsNullOrWhiteSpace($OutputRoot)) { . (Join-Path $deploymentDir '../Deployment-Helpers.ps1'); $OutputRoot = (Get-DeploymentPaths).Packages }
    $outputBase = [IO.Path]::GetFullPath($OutputRoot)
    $sourceFull = [IO.Path]::GetFullPath($source).TrimEnd('\','/')
    if ($outputBase.TrimEnd('\','/') -ieq $sourceFull -or $outputBase.StartsWith($sourceFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Output directory cannot be inside source directory.'
    }
    . (Join-Path $deploymentDir 'Package-Helpers.ps1')
    $destination = Join-Path $outputBase $Server
    $stage = Join-Path $outputBase ('.staging-' + $Server + '-' + [guid]::NewGuid().ToString('N'))
    $excludeExtensions = @('.pdb','.ilk','.exp','.obj','.tmp','.log')
    $excludeDirs = @('obj','.vs')
    # AccountServer is the only project in the supplied GameServer source that
    # ships an appsettings.json. A shared flat Release output can therefore
    # contain AccountServer secrets; never propagate them to other roles.
    $accountSettingsSource = Join-Path $serverRoot 'AccountServer\appsettings.json'
    $accountSettingsName = 'appsettings.json'
    $configNames = @('appsettings.json', 'appsettings.Development.json', 'appsettings.Production.json', 'appsettings.Staging.json')
    if ($isShared -and $Server -eq 'AccountServer' -and -not (Test-Path -LiteralPath $accountSettingsSource -PathType Leaf)) {
        Write-Warning 'AccountServer source appsettings.json not found. Verify the shared Release appsettings.json before deploying.'
    }
    if ($isShared -and $Server -eq 'PatchServer') {
        Write-Warning 'PatchServer requires Patch:Root and Patch:Release. Provide these via environment variables (Patch__Root / Patch__Release), command-line configuration, or a dedicated PatchServer appsettings.json; AccountServer appsettings.json will NOT be copied.'
    }
    $files = @(Get-ChildItem -LiteralPath $source -Recurse -File -Force | Where-Object {
        $relative = $_.FullName.Substring($sourceFull.Length).TrimStart('\','/')
        $segments = $relative -split '[\\/]'
        # Exclude compiler-generated XML documentation only when a matching assembly exists.
        $isAssemblyDocumentation = $_.Extension -ieq '.xml' -and (
            (Test-Path -LiteralPath (Join-Path $_.DirectoryName ($_.BaseName + '.dll')) -PathType Leaf) -or
            (Test-Path -LiteralPath (Join-Path $_.DirectoryName ($_.BaseName + '.exe')) -PathType Leaf))
        $topLevel = ($segments.Count -eq 1)
        $otherRoleFile = $false
        if ($isShared -and $topLevel) {
            foreach ($stem in $otherEntryStems) {
                if ($_.Name -ieq ($stem + '.exe') -or
                    $_.Name -ieq ($stem + '.dll') -or
                    $_.Name -ieq ($stem + '.deps.json') -or
                    $_.Name -ieq ($stem + '.runtimeconfig.json') -or
                    $_.Name -ieq ($stem + '.runtimeconfig.dev.json')) {
                    $otherRoleFile = $true
                    break
                }
            }
        }
        # In shared output, top-level appsettings*.json belongs to the
        # AccountServer build. Do not leak its secrets into other packages.
        $foreignAppSettings = $isShared -and $Server -ne 'AccountServer' -and
            $topLevel -and ($_.Name -match '^appsettings(?:\.[^.]+)?\.json$')
        (-not $isAssemblyDocumentation) -and
        ($excludeExtensions -notcontains $_.Extension.ToLowerInvariant()) -and
        (-not $foreignAppSettings) -and
        (@($segments | Where-Object { $excludeDirs -contains $_ }).Count -eq 0) -and
        (-not $otherRoleFile)
    })
    if ($isShared) {
        $chosenEntry = @($files | Where-Object { $exeNames[$Server] -contains $_.Name })
        if ($chosenEntry.Count -eq 0) { throw "Selected executable missing for $Server" }
    }
    if ($files.Count -eq 0) { throw "No files found in $source" }
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    $totalBytes = [long]0
    try {
        foreach ($file in $files) {
            $relative = $file.FullName.Substring($sourceFull.Length).TrimStart('\','/')
            $target = Join-Path $stage $relative
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target -Force
            $totalBytes += $file.Length
        }
        if ($isShared -and $Server -eq 'AccountServer' -and
            -not (Test-Path -LiteralPath (Join-Path $stage $accountSettingsName) -PathType Leaf) -and
            (Test-Path -LiteralPath $accountSettingsSource -PathType Leaf)) {
            Copy-Item -LiteralPath $accountSettingsSource -Destination (Join-Path $stage $accountSettingsName) -Force
            $totalBytes += (Get-Item -LiteralPath $accountSettingsSource).Length
            Write-Warning 'AccountServer appsettings.json copied from source tree; verify secrets before deployment.'
        }
        # Use source-controlled configuration for the two server roles that load
        # Config/*.json. A shared Release folder may contain stale configuration.
        $roleConfigFiles = @{
            GatewayServer = @('gatewayserver_config.json', 'gatewayserver_account_config.json', 'GatewayServer.Features.json', 'ServerHeartbeat.json')
            ZoneServer = @('zoneserver_config.json', 'ZoneServer.Features.json', 'ServerHeartbeat.json')
        }
        $launchConfig = ''
        if ($roleConfigFiles.ContainsKey($Server)) {
            $launchConfig = if ($Server -eq 'GatewayServer') { 'gatewayserver_account_config.json' } else { 'zoneserver_config.json' }
            $configSource = Join-Path $serverRoot 'Config'
            if (-not (Test-Path -LiteralPath (Join-Path $configSource $launchConfig) -PathType Leaf)) {
                throw "Required configuration missing from GameServer\Config: $launchConfig"
            }
            $configDestination = Join-Path $stage 'Config'
            New-Item -ItemType Directory -Path $configDestination -Force | Out-Null
            # Remove files belonging to the other role when packaging from shared Release.
            if ($isShared) {
                Get-ChildItem -LiteralPath $configDestination -File -ErrorAction SilentlyContinue |
                    Where-Object { $roleConfigFiles[$Server] -notcontains $_.Name } |
                    Remove-Item -Force
            }
            foreach ($name in $roleConfigFiles[$Server]) {
                $sourceConfigFile = Join-Path $configSource $name
                if (Test-Path -LiteralPath $sourceConfigFile -PathType Leaf) {
                    Copy-Item -LiteralPath $sourceConfigFile -Destination (Join-Path $configDestination $name) -Force
                }
            }
            Write-Host "[CONFIG] $Server configuration staged from GameServer\Config"
        }
        # ZoneServer configuration uses GameDataDir=../GameData, relative to the
        # package working directory. Collect the shared dataset at Packages/GameData.
        # Fail before publishing the ZoneServer package if required data is absent.
        if ($Server -in @('ZoneServer','XlsxConverter')) {
            $dataCandidates = @()
            if (-not [string]::IsNullOrWhiteSpace($GameDataDirectory)) {
                $dataCandidates = @([IO.Path]::GetFullPath($GameDataDirectory))
            } else {
                $dataCandidates = @(
                    (Join-Path $repoRoot 'GameData'),
                    (Join-Path $serverRoot 'GameData'),
                    (Join-Path $releaseRoot 'GameData')
                )
            }
            $dataSource = $null
            foreach ($candidate in $dataCandidates) {
                if ($Server -eq 'XlsxConverter') {
                    if ((Test-Path -LiteralPath $candidate -PathType Container) -and
                        @(Get-ChildItem -LiteralPath $candidate -Filter '*.xlsx' -File | Where-Object { $_.Name -notlike '~$*' }).Count -gt 0) {
                        $dataSource = $candidate
                        break
                    }
                    continue
                }
                if ((Test-Path -LiteralPath (Join-Path $candidate 'Hero.json') -PathType Leaf) -and
                    (Test-Path -LiteralPath (Join-Path $candidate 'Monster.json') -PathType Leaf)) {
                    $dataSource = $candidate
                    break
                }
            }
            if (-not $dataSource) {
                if ($Server -eq 'XlsxConverter') { throw "XlsxConverter GameData source with Excel files not found. Checked: $($dataCandidates -join '; '). Existing package was not replaced." }
                throw "ZoneServer GameData source not found (Hero.json and Monster.json required). Checked: $($dataCandidates -join '; '). Pass -GameDataDirectory with the folder containing generated JSON data. Existing package was not replaced."
            }
            $dataSourceFull = [IO.Path]::GetFullPath($dataSource).TrimEnd('\','/')
            $sharedData = Join-Path $outputBase 'GameData'
            $sharedDataFull = [IO.Path]::GetFullPath($sharedData).TrimEnd('\','/')
            if ($sharedDataFull -ieq $dataSourceFull -or
                $sharedDataFull.StartsWith($dataSourceFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
                $dataSourceFull.StartsWith($sharedDataFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'GameData destination cannot equal or be inside the GameData source.'
            }
            $dataStage = Join-Path $outputBase ('.staging-GameData-' + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $dataStage -Force | Out-Null
            try {
                # Preserve all runtime GameData content including Maps and manifests.
                Get-ChildItem -LiteralPath $dataSource -Force | ForEach-Object {
                    Copy-Item -LiteralPath $_.FullName -Destination $dataStage -Recurse -Force
                }
                if ($Server -eq 'XlsxConverter' -and @(Get-ChildItem -LiteralPath $dataStage -Filter '*.xlsx' -File | Where-Object { $_.Name -notlike '~$*' }).Count -eq 0) {
                    throw 'Excel files missing after GameData copy.'
                }
                $requiredFiles = if ($Server -eq 'ZoneServer') { @('Hero.json','Monster.json') } else { @() }
                foreach ($required in $requiredFiles) {
                    if (-not (Test-Path -LiteralPath (Join-Path $dataStage $required) -PathType Leaf)) {
                        throw "Required GameData missing after copy: $required"
                    }
                }
                Publish-PackageDirectory -Stage $dataStage -Destination $sharedData
                Write-Host "[GAMEDATA] Collected $dataSource -> $sharedData"
            } finally {
                if (Test-Path -LiteralPath $dataStage) {
                    Remove-Item -LiteralPath $dataStage -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
        }
        # GatewayServer resolves SchemaDir relative to its process working directory.
        # gatewayserver_account_config.json currently specifies Persistence/Schema,
        # so SQL scripts must live inside Packages/GatewayServer/Persistence/Schema.
        # Do not execute migration SQL as part of collection.
        if ($Server -eq 'GatewayServer') {
            $schemaSource = Join-Path $repoRoot 'DatabaseMigrator\Schema\Game'
            $schemaDestination = Join-Path $stage 'Persistence\Schema'
            $gatewayConfigPath = Join-Path $stage 'Config\gatewayserver_account_config.json'
            $schemaSetting = ''
            if (Test-Path -LiteralPath $gatewayConfigPath -PathType Leaf) {
                $gatewayConfig = Get-Content -LiteralPath $gatewayConfigPath -Raw | ConvertFrom-Json
                $schemaSetting = [string]$gatewayConfig.SchemaDir
            }
            if ($schemaSetting -eq 'Persistence/Schema' -or $schemaSetting -eq 'Persistence\Schema') {
                if (-not (Test-Path -LiteralPath $schemaSource -PathType Container)) {
                    throw "GatewayServer schema source missing: $schemaSource. Existing package was not replaced."
                }
                $sqlFiles = @(Get-ChildItem -LiteralPath $schemaSource -Filter '*.sql' -File)
                if ($sqlFiles.Count -eq 0) {
                    throw "GatewayServer schema source has no SQL scripts: $schemaSource. Existing package was not replaced."
                }
                # Remove stale files in the staged schema folder before copying.
                if (Test-Path -LiteralPath $schemaDestination) {
                    Remove-Item -LiteralPath $schemaDestination -Recurse -Force
                }
                New-Item -ItemType Directory -Path $schemaDestination -Force | Out-Null
                Get-ChildItem -LiteralPath $schemaSource -Force | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $schemaDestination -Recurse -Force }
                $copiedSql = @(Get-ChildItem -LiteralPath $schemaDestination -Filter '*.sql' -File)
                if ($copiedSql.Count -ne $sqlFiles.Count) {
                    throw "GatewayServer schema copy incomplete: expected $($sqlFiles.Count), got $($copiedSql.Count)."
                }
                Write-Host "[SCHEMA] GatewayServer: $($copiedSql.Count) SQL files copied to Persistence\Schema"
            } elseif ($schemaSetting -eq 'embedded' -or [string]::IsNullOrWhiteSpace($schemaSetting)) {
                Write-Host "[SCHEMA] GatewayServer uses embedded or disabled schema migrations; no external SQL directory required."
            } else {
                Write-Warning "GatewayServer has a custom SchemaDir '$schemaSetting'; schema collection was not altered. Verify this path before deployment."
            }
        }
        $launchFile = New-PackageLauncher -Directory $stage -ExecutableNames $exeNames[$Server]
        $summary = @("Server: $Server", "Source: $source", "Destination: $destination", "Files: $($files.Count)", "Bytes: $totalBytes", "Created: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')", "SharedRelease: $isShared", 'Review secrets, shared DLLs and external dependencies before deployment.')
        $summary | Set-Content -LiteralPath (Join-Path $stage '_collection-info.txt') -Encoding UTF8
        Publish-PackageDirectory -Stage $stage -Destination $destination
        $rootLauncher = Write-PackageRootLauncher -OutputRoot $outputBase -PackageName $Server -ExecutableName $launchFile -ConfigFile $launchConfig
        Write-Host "[LAUNCHER] $rootLauncher"
        if ($Server -eq 'XlsxConverter') {
            $cleanLauncher = Write-XlsxConverterCleanLauncher -OutputRoot $outputBase
            Write-Host "[CLEAN LAUNCHER] $cleanLauncher"
        }
    } catch {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }
    Write-Host '[SUCCESS] Server files collected.' -ForegroundColor Green
    $summary | ForEach-Object { Write-Host $_ }
    exit 0
} catch {
    Write-Host "[ERROR] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
