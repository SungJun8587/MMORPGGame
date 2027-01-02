[CmdletBinding()]
param([string]$Root=(Join-Path $PSScriptRoot '../../..'),[string]$OutputDir)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../Deployment-Helpers.ps1')
if (!$OutputDir) { $OutputDir = (Get-DeploymentPaths).Packages }
$source=Join-Path $Root 'DatabaseMigrator'
$stage=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
try {
 New-Item -ItemType Directory -Path $stage | Out-Null
 & dotnet publish (Join-Path $source 'DatabaseMigrator.csproj') -c Release -r win-x64 --self-contained false -o (Join-Path $stage 'Bin')
 if($LASTEXITCODE -ne 0){throw 'Publish failed.'}
 foreach($name in @('DatabaseMigrator.exe','DatabaseMigrator.dll','DatabaseMigrator.deps.json','DatabaseMigrator.runtimeconfig.json','MySqlConnector.dll')) {
  if(!(Test-Path -LiteralPath (Join-Path $stage "Bin\$name") -PathType Leaf)){throw "Missing binary: $name"}
 }
 foreach($dir in @('Account','Game','ManagedGame')) {
  $dest=Join-Path $stage "Schema\$dir"
  New-Item -ItemType Directory -Path $dest -Force | Out-Null
  Get-ChildItem -LiteralPath (Join-Path $source "Schema\$dir") -File -Filter '*.sql' | Copy-Item -Destination $dest
 }
 New-Item -ItemType Directory -Path (Join-Path $stage 'Config') | Out-Null
 Copy-Item -LiteralPath (Join-Path $source 'Config\DatabaseMigrationPlan.json') -Destination (Join-Path $stage 'Config')
 foreach($name in @('DatabaseMigrator_Run.bat','DatabaseMigrator_Clean_Run.bat','DatabaseMigrator_Clean_Run.ps1','DatabaseMigrator_Deployment.md')) {Copy-Item -LiteralPath (Join-Path $PSScriptRoot "DatabaseMigrator\$name") -Destination $stage}
 # Publish output must not contain configuration secrets or backup files.
 if(Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object {$_.Name -match '^(ServerSecrets|Infrastructure|ServerTopology|ServerDefaults)\.json$|\.sql\.gz$'}){throw 'Unexpected sensitive file in package.'}
 New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $out=Join-Path $OutputDir ('DatabaseMigrator({0}).zip' -f (Get-Date -Format yyyyMMdd-HHmmss))
 [IO.Compression.ZipFile]::CreateFromDirectory($stage,$out)
 Write-Host $out
} finally {if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}}
