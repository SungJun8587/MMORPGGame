[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../../..')).Path
$project=Join-Path $root 'DatabaseMigrator\DatabaseMigrator.csproj'
$dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
& $dotnet build $project -c Release
exit $LASTEXITCODE
