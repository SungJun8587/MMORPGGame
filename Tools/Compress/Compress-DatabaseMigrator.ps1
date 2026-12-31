param([string]$Root=(Join-Path $PSScriptRoot '../..'))
$ErrorActionPreference='Stop'
$source=Join-Path $Root 'DatabaseMigrator'
# Explicit allowlist; never collect backups or local credentials.
$stage=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
try {
 New-Item -ItemType Directory -Path $stage | Out-Null
 foreach($name in @('DatabaseMigrator.csproj','DatabaseMigrator.sln','Program.cs','Plan.cs','Provisioner.cs','BackupManager.cs','README.md','.gitignore','Schema','Config\DatabaseMigrationPlan.json')) {
  $src=Join-Path $source $name
  if(!(Test-Path -LiteralPath $src)){throw "Missing source: $name"}
  $dest=Join-Path $stage $name
  New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
  if($name -eq 'Schema') {
   foreach($dir in @('Account','Game','ManagedGame')) {
    $target=Join-Path $dest $dir
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $src $dir) -File -Filter '*.sql' | Copy-Item -Destination $target
   }
  } else { Copy-Item -LiteralPath $src -Destination $dest }
 }
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $out=Join-Path $PSScriptRoot ('DatabaseMigrator({0}).zip' -f (Get-Date -Format yyyyMMdd-HHmmss))
 [IO.Compression.ZipFile]::CreateFromDirectory($stage,$out)
 Write-Host $out
} finally {if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}}
