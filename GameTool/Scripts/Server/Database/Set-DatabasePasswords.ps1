# Configure database credentials for the current PowerShell process only.
[CmdletBinding()]
param([string]$AdminUser = "root")

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Set-DbPassword([string]$Name) {
    $secure = Read-Host $Name -AsSecureString
    if ($secure.Length -eq 0) {
        throw "Password cannot be empty: $Name"
    }
    try {
        $credential = [PSCredential]::new("db", $secure)
        Set-Item -LiteralPath "Env:$Name" -Value $credential.GetNetworkCredential().Password
    }
    finally {
        $secure.Dispose()
    }
}

$env:MMO_DB_ADMIN_USER = $AdminUser

Set-DbPassword "MMO_DB_ADMIN_PASSWORD"
Set-DbPassword "MMO_ACCOUNT_DB_PASSWORD"
Set-DbPassword "MMO_GAME01_DB_PASSWORD"
Set-DbPassword "MMO_GAME02_DB_PASSWORD"

Write-Host "[OK] Database credentials configured in the current PowerShell session." -ForegroundColor Green
Write-Host "Run Initialize-Database.bat or Validate-Database.bat from this same session."
