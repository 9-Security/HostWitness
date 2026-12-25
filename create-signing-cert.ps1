# Create self-signed code signing certificate for HostWitness.
# Run once to generate certs\HostWitness.pfx; publish.cmd invokes Sign-HostWitness.ps1 to sign the exe when the PFX exists.
# Subject uses ASCII-only (L=Taipei, S=Taiwan, C=TW) to avoid garbled text in Windows signature details.
# The PFX password has no default: pass -Password, set $env:HOSTWITNESS_PFX_PASSWORD, or type it when asked.
# Signing reads it from $env:HOSTWITNESS_PFX_PASSWORD.
param(
    [securestring]$Password,
    [string]$Email = "shar@nine-security.com"
)

$ErrorActionPreference = "Stop"
if (-not $Password) {
    if ($env:HOSTWITNESS_PFX_PASSWORD) {
        $Password = ConvertTo-SecureString -String $env:HOSTWITNESS_PFX_PASSWORD -AsPlainText -Force
    } else {
        $Password = Read-Host "Password for the new PFX" -AsSecureString
    }
}
if ($Password.Length -eq 0) {
    throw "A PFX password is required."
}
$root = $PSScriptRoot
$certsDir = Join-Path $root "certs"
$pfxPath = Join-Path $certsDir "HostWitness.pfx"

if (-not (Test-Path $certsDir)) {
    New-Item -ItemType Directory -Path $certsDir -Force | Out-Null
}

# Subject: ASCII-only to prevent ??? in Windows "Digital Signature Details" dialog
$subject = "CN=nine-security Inc., O=nine-security Inc., OU=Nine-Security, L=Taipei, S=Taiwan, C=TW, E=$Email"

Write-Host "Creating code signing certificate (E=$Email)..."
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation "Cert:\CurrentUser\My" -NotAfter (Get-Date).AddYears(10) -KeyAlgorithm RSA -KeyLength 2048

Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $Password | Out-Null

# Remove from store so only the PFX is used (optional; re-import from PFX when needed)
Remove-Item -Path "Cert:\CurrentUser\My\$($cert.Thumbprint)" -Force -ErrorAction SilentlyContinue

Write-Host "Certificate exported to: $pfxPath"
Write-Host "To sign on publish: set `$env:HOSTWITNESS_PFX_PASSWORD to this password, then run .\publish.cmd"
