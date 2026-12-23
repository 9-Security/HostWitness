<#
.SYNOPSIS
    Sets up and runs a HostWitness evidence intake on a lab server for the multi-host validation round.

.DESCRIPTION
    Run as Administrator on the machine that will receive the bundles. In one go it:
      1. creates (or reuses) a self-signed TLS certificate for -DnsName,
      2. binds it to -Port with netsh (HTTP.sys) and opens the port in Windows Firewall,
      3. creates a random intake token (or reuses the existing one),
      4. writes the certificate and token into the "target" folder of this kit, for the investigated hosts,
      5. starts the intake (HostWitness.Agent.exe intake) in this window. Press Ctrl+C to stop it.

    For lab use. In production use a certificate from your internal CA instead of a self-signed one.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-Intake.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-Intake.ps1 -RepoPath D:\cases\LAB-01 -Port 8443
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-Intake.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [string]$DnsName = "intake.lab.local",
    [int]$Port = 8443,
    [string]$RepoPath = "C:\HostWitnessLab\repo",
    [string]$StateDir = "C:\HostWitnessLab\intake",
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$kitRoot = Split-Path -Parent $PSScriptRoot
$agent = Join-Path $PSScriptRoot "HostWitness.Agent.exe"
$targetDir = Join-Path $kitRoot "target"
$tokenFile = Join-Path $StateDir "token.txt"
$ruleName = "HostWitness intake $Port"

function Assert-Admin {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Run this script as Administrator (it binds a certificate and opens a firewall port)."
    }
}

function Write-Step([string]$text) { Write-Host "`n== $text" -ForegroundColor Cyan }

Assert-Admin

if ($Uninstall) {
    Write-Step "Removing the lab intake setup"
    & netsh http delete sslcert ipport=0.0.0.0:$Port | Out-Null
    Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq "CN=$DnsName" } | Remove-Item
    Write-Host "Removed the certificate binding, firewall rule and certificate. The repository ($RepoPath) and token were kept."
    exit 0
}

if (-not (Test-Path $agent)) { throw "HostWitness.Agent.exe not found next to this script ($agent)." }
New-Item -ItemType Directory -Force -Path $StateDir, $RepoPath, $targetDir | Out-Null

Write-Step "1/5 TLS certificate for $DnsName"
$cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq "CN=$DnsName" -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
    Sort-Object NotAfter -Descending | Select-Object -First 1
if ($cert) {
    Write-Host "Reusing certificate $($cert.Thumbprint) (valid until $($cert.NotAfter))."
} else {
    $cert = New-SelfSignedCertificate -DnsName $DnsName -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(1)
    Write-Host "Created certificate $($cert.Thumbprint)."
}
$cerPath = Join-Path $targetDir "intake.cer"
Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
Write-Host "Exported the public certificate to $cerPath"

Write-Step "2/5 HTTPS binding on port $Port and firewall"
try { & netsh http delete sslcert ipport=0.0.0.0:$Port | Out-Null } catch { } # none bound yet is fine
$appId = "{" + [guid]::NewGuid().ToString() + "}"
$bind = & netsh http add sslcert ipport=0.0.0.0:$Port certhash=$($cert.Thumbprint) appid=$appId
if ($LASTEXITCODE -ne 0) { throw "netsh http add sslcert failed: $bind" }
Write-Host "Bound the certificate to 0.0.0.0:$Port."
if (-not (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow | Out-Null
    Write-Host "Opened TCP $Port in Windows Firewall."
} else {
    Write-Host "Firewall rule already present."
}

Write-Step "3/5 Intake token"
if (Test-Path $tokenFile) {
    Write-Host "Reusing the token in $tokenFile"
} else {
    $token = (& $agent intake --new-token).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $token) { throw "Could not generate a token." }
    Set-Content -Path $tokenFile -Value $token -Encoding Ascii -NoNewline
    Write-Host "Created a new token in $tokenFile"
}

Write-Step "4/5 Files for the investigated hosts"
Copy-Item $tokenFile (Join-Path $targetDir "token.txt") -Force
$addresses = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" } |
    Select-Object -ExpandProperty IPAddress
Write-Host "Copied intake.cer and token.txt into $targetDir"
Write-Host "Copy the whole 'target' folder to each investigated host and run there:"
foreach ($ip in $addresses) {
    Write-Host "    powershell -ExecutionPolicy Bypass -File .\Setup-Target.ps1 -ServerIp $ip" -ForegroundColor Yellow
}
Write-Host "(Use the address on the network the investigated hosts share with this server.)"

Write-Step "5/5 Starting the intake (Ctrl+C to stop)"
Write-Host "Repository: $RepoPath"
Write-Host "Audit log:  $RepoPath\.intake\audit\intake-audit.jsonl"
& $agent intake "--repo=$RepoPath" "--prefix=https://+:$Port/" "--token-file=$tokenFile"
exit $LASTEXITCODE
