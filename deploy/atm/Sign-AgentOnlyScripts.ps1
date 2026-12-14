#Requires -Version 5.1
<#
.SYNOPSIS
    Authenticode-signs the PowerShell scripts of the Agent-only package, so they run under an execution policy that requires signed scripts (AllSigned, or RemoteSigned
    for downloaded files) without anyone lowering the policy or unblocking files.

.DESCRIPTION
    Signs every *.ps1 in -Path with SHA-256 and (optionally) an RFC 3161 timestamp, then verifies each signature with Test-AgentOnlyScriptSignatures.ps1. The certificate must be a
    code-signing certificate with a private key: either already in a certificate store (-CertificateThumbprint, CurrentUser\My or LocalMachine\My) or in a PFX file (-PfxPath), whose
    password is read from the environment variable named by -PfxPasswordVariable (never a command-line argument, never stored in the repository).
    Run this in the release pipeline AFTER the scripts are staged and BEFORE SHA256SUMS.txt is written (Build-AgentOnlyPackage.ps1 does exactly that with -SignScripts), because a
    signature changes the file. The package carries only the PUBLIC certificate side: the signature. Sign the MSI and the Agent executable separately with signtool.
    -DryRun lists what would be signed and signs nothing. This script never changes an execution policy and never removes Zone.Identifier.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [string]$CertificateThumbprint,
    [string]$PfxPath,
    [string]$PfxPasswordVariable = 'ATM360_SIGNING_PFX_PASSWORD',
    [string]$TimestampServer,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')
$Path = Resolve-AbsolutePath $Path
if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "Folder not found: $Path" }
$files = @(Get-ChildItem -LiteralPath $Path -Filter *.ps1 -File -Recurse | Sort-Object FullName)
if ($files.Count -eq 0) { throw "No .ps1 files under $Path" }
if (-not $CertificateThumbprint -and -not $PfxPath) { throw 'Give -CertificateThumbprint (a code-signing certificate in a store) or -PfxPath.' }
if ($DryRun) { $files | ForEach-Object { Write-Host "[dry run] would sign $($_.FullName)" }; return }

if ($PfxPath) {
    $pw = [Environment]::GetEnvironmentVariable($PfxPasswordVariable)
    if (-not $pw) { throw "Set the environment variable $PfxPasswordVariable to the PFX password (it is never accepted as an argument)." }
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 (Resolve-AbsolutePath $PfxPath), $pw
}
else {
    $thumb = ($CertificateThumbprint -replace '\s', '').ToUpper()
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue | Where-Object Thumbprint -eq $thumb | Select-Object -First 1
    if (-not $cert) { throw "Certificate $thumb was not found in CurrentUser\My or LocalMachine\My." }
}
if (-not $cert.HasPrivateKey) { throw 'The signing certificate has no private key.' }
$eku = @($cert.Extensions | Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } | ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
if ($eku -notcontains '1.3.6.1.5.5.7.3.3') { throw 'The certificate is not a code-signing certificate (enhanced key usage 1.3.6.1.5.5.7.3.3 is missing).' }
if ($cert.NotAfter -le [datetime]::Now) { throw "The signing certificate expired on $($cert.NotAfter)." }

foreach ($f in $files) {
    $args2 = @{ FilePath = $f.FullName; Certificate = $cert; HashAlgorithm = 'SHA256' }
    if ($TimestampServer) { $args2.TimestampServer = $TimestampServer }
    $sig = Set-AuthenticodeSignature @args2
    if (-not $sig.SignerCertificate) { throw "Signing failed for $($f.Name): $($sig.StatusMessage)" }
    Write-Host "signed $($f.Name) with $($sig.SignerCertificate.Subject)"
}
$verify = Join-Path $PSScriptRoot 'Test-AgentOnlyScriptSignatures.ps1'
& $verify -Path $Path -ExpectedThumbprint $cert.Thumbprint -AllowUntrustedRoot:($cert.Issuer -eq $cert.Subject)
if ($LASTEXITCODE -ne 0) { throw 'Signature verification failed after signing.' }
