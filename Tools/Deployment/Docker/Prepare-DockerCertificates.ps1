[CmdletBinding()]
param([string]$CertificateDirectory = (Join-Path $env:LOCALAPPDATA 'MMORPGGame/DockerStack/certs'))
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $CertificateDirectory | Out-Null
$pfx = Join-Path $CertificateDirectory 'account.pfx'
$pem = Join-Path $CertificateDirectory 'ca-bundle.pem'
$password = $env:MMORPG_ACCOUNT_CERTIFICATE_PASSWORD
if ([string]::IsNullOrWhiteSpace($password)) { $password = [Net.NetworkCredential]::new('',(Read-Host 'PFX password' -AsSecureString)).Password }
if ([string]::IsNullOrWhiteSpace($password)) { throw 'PFX password required.' }
if (!(Test-Path $pfx)) {
    if (Test-Path $pem) { throw 'Existing PEM without PFX; inspect or back up before creating a new pair.' }
    & dotnet dev-certs https --trust
    if ($LASTEXITCODE) { throw 'Certificate trust failed.' }
    & dotnet dev-certs https -ep $pfx -p $password
    if ($LASTEXITCODE -or !(Test-Path $pfx)) { throw 'PFX export failed.' }
}
$cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx,$password)
try {
    if (!$cert.HasPrivateKey -or $cert.NotAfter -le (Get-Date).AddDays(7) -or $cert.NotBefore -gt (Get-Date)) { throw 'Invalid or expiring PFX.' }
    $public = "-----BEGIN CERTIFICATE-----`n" + [Convert]::ToBase64String($cert.RawData,[Base64FormattingOptions]::InsertLineBreaks) + "`n-----END CERTIFICATE-----`n"
    if (!(Test-Path $pem)) { [IO.File]::WriteAllText($pem,$public,[Text.Encoding]::ASCII) }
    $existing = [IO.File]::ReadAllText($pem) -replace '\s',''
    if (!$existing.Contains(($public -replace '\s',''))) { throw 'PEM does not contain the PFX public certificate.' }
    $env:MMORPG_ACCOUNT_CERTIFICATE_PASSWORD = $password
    Write-Host '[PASS] Certificate pair checked.'
} finally { $cert.Dispose() }
