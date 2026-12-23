<#
.SYNOPSIS
    Prepares an investigated host for the multi-host validation round, collects with HostWitness.Agent and
    publishes the bundle to the lab intake.

.DESCRIPTION
    Run from the "target" folder of the lab kit (it holds HostWitness.Agent.exe, intake.cer and token.txt,
    the last two written by Setup-Intake.ps1 on the server). As Administrator it:
      1. trusts the intake's certificate (LocalMachine\Root),
      2. points -DnsName at -ServerIp in the hosts file,
      3. checks that the intake answers over HTTPS with this token,
      4. collects for -Seconds and publishes the bundle to the intake,
      5. writes a result file (results\<computer>-<time>.txt) to paste back: OS, exit code and full output.

    -CollectOnly skips steps 1-2 (for a second run, or a run as a standard user to test that case).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-Target.ps1 -ServerIp 192.168.10.5
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-Target.ps1 -CollectOnly -AgentArgs "--evtx=D:\big\Security.evtx"
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-Target.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [string]$ServerIp,
    [string]$DnsName = "intake.lab.local",
    [int]$Port = 8443,
    [int]$Seconds = 60,
    [string]$OutDir = "C:\HostWitnessLab\out",
    [string[]]$AgentArgs = @(),
    [switch]$CollectOnly,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$agent = Join-Path $here "HostWitness.Agent.exe"
$cerPath = Join-Path $here "intake.cer"
$tokenFile = Join-Path $here "token.txt"
$hostsFile = Join-Path $env:SystemRoot "System32\drivers\etc\hosts"
$marker = "# HostWitness lab intake"
$intakeUrl = "https://${DnsName}:$Port/"

function Test-Admin {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Write-Step([string]$text) { Write-Host "`n== $text" -ForegroundColor Cyan }

function Remove-HostsEntry {
    $lines = Get-Content $hostsFile | Where-Object { $_ -notlike "*$marker" }
    Set-Content -Path $hostsFile -Value $lines -Encoding Ascii
}

$isAdmin = Test-Admin

if ($Uninstall) {
    if (-not $isAdmin) { throw "Run -Uninstall as Administrator." }
    Remove-HostsEntry
    if (Test-Path $cerPath) {
        $thumb = (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cerPath).Thumbprint
        Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.Thumbprint -eq $thumb } | Remove-Item
    }
    Write-Host "Removed the hosts entry and the trusted intake certificate. Collected output in $OutDir was kept."
    exit 0
}

foreach ($file in $agent, $cerPath, $tokenFile) {
    if (-not (Test-Path $file)) { throw "Missing $file. Copy the whole 'target' folder after running Setup-Intake.ps1 on the server." }
}

if (-not $CollectOnly) {
    if (-not $isAdmin) { throw "Run as Administrator (it trusts a certificate and edits the hosts file), or pass -CollectOnly." }
    if (-not $ServerIp) { throw "Pass -ServerIp <the intake server's address>." }

    Write-Step "1/5 Trust the intake certificate"
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cerPath
    if (Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }) {
        Write-Host "Already trusted ($($cert.Thumbprint))."
    } else {
        Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        Write-Host "Imported $($cert.Subject) into Trusted Root (lab only; remove with -Uninstall)."
    }

    Write-Step "2/5 hosts entry: $DnsName -> $ServerIp"
    Remove-HostsEntry
    Add-Content -Path $hostsFile -Value "$ServerIp`t$DnsName`t$marker" -Encoding Ascii
    Write-Host "Done."
} else {
    Write-Host "-CollectOnly: skipping certificate and hosts setup."
}

Write-Step "3/5 Check the intake over HTTPS"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$token = (Get-Content $tokenFile -Raw).Trim()
$probe = "${intakeUrl}bundles/00000000-0000-0000-0000-000000000000/status"
try {
    $response = Invoke-WebRequest -Uri $probe -Headers @{ Authorization = "Bearer $token" } -UseBasicParsing -TimeoutSec 20
    Write-Host "Intake reachable, certificate trusted, token accepted (HTTP $($response.StatusCode))." -ForegroundColor Green
} catch {
    $status = $null
    if ($_.Exception.Response) { $status = [int]$_.Exception.Response.StatusCode }
    Write-Host "Intake check FAILED: $($_.Exception.Message)" -ForegroundColor Red
    if ($status -eq 401) { Write-Host "The token was rejected: copy token.txt from the server again." }
    elseif ($status) { Write-Host "The intake answered HTTP $status." }
    else { Write-Host "Check: the server IP, that Setup-Intake.ps1 is still running, the firewall, and the certificate." }
    Write-Host "Continuing anyway, so the Agent's own error is recorded too."
}

Write-Step "4/5 Collect for $Seconds s and publish to $intakeUrl"
New-Item -ItemType Directory -Force -Path $OutDir, (Join-Path $here "results") | Out-Null
$arguments = @($OutDir, "$Seconds", "--repo=$intakeUrl", "--repo-token-file=$tokenFile") + $AgentArgs
$started = Get-Date
$ErrorActionPreference = "Continue" # the Agent writes warnings to stderr; they must not stop the script
& $agent @arguments 2>&1 | ForEach-Object { "$_" } | Tee-Object -Variable lines # shown live and kept
$exitCode = $LASTEXITCODE
$ErrorActionPreference = "Stop"
$elapsed = [int]((Get-Date) - $started).TotalSeconds

$meaning = switch ($exitCode) {
    0 { "success: collected, exported and published" }
    1 { "export or general failure" }
    2 { "a provider failed to stop; nothing exported" }
    3 { "exported, but publishing to the intake FAILED" }
    5 { "exported and published, but evidence is INCOMPLETE (expected when not run as Administrator)" }
    default { "unexpected exit code" }
}

Write-Step "5/5 Result"
$os = Get-CimInstance Win32_OperatingSystem
$resultFile = Join-Path $here ("results\{0}-{1}.txt" -f $env:COMPUTERNAME, (Get-Date -Format "yyyyMMdd-HHmmss"))
$report = @(
    "Computer:   $env:COMPUTERNAME"
    "OS:         $($os.Caption) $($os.Version) (build $($os.BuildNumber))"
    "Admin:      $isAdmin"
    "Started:    $($started.ToString('yyyy-MM-dd HH:mm:ss')) ($elapsed s)"
    "Command:    HostWitness.Agent.exe $($arguments -join ' ')"
    "Exit code:  $exitCode - $meaning"
    ""
    "----- Agent output -----"
) + $lines
Set-Content -Path $resultFile -Value $report -Encoding UTF8

$color = if ($exitCode -eq 0) { "Green" } elseif ($exitCode -eq 5) { "Yellow" } else { "Red" }
Write-Host "Exit code $exitCode - $meaning" -ForegroundColor $color
Write-Host "Result saved to $resultFile"
Write-Host "Paste that file's contents back for review."
exit $exitCode
