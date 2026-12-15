#Requires -Version 5.1
<#
.SYNOPSIS
    Creates a DEV-only certificate authority, the server certificate and one ATM client certificate per terminal, with .NET (no OpenSSL, no makecert).
    Works on Windows PowerShell 5.1 and PowerShell 7 (Windows or Linux).

.DESCRIPTION
    Output goes to -OutputPath, which is OUTSIDE the server package and must stay on the machine that needs it:
        dev-ca.crt                  public CA certificate. Install it in LocalMachine\Root on the server (Install-ATM360Server.ps1 -TrustDevCa) so agent certificates chain.
        server.pfx                  server TLS certificate (SAN = -ServerName). Import into LocalMachine\My on the server (the installer does this).
        client-<TerminalId>.pfx     one ATM client certificate, CN = TerminalId, clientAuth only. Import into LocalMachine\My on that ATM.
        passwords.txt               generated PFX passwords. Restrict access to it, then delete it once the PFXs are imported.
        rogue-<TerminalId>.pfx      with -WithRogue: same CN issued by a different CA, for the negative test (it must be REFUSED).
    The CA private key is kept only in dev-ca.pfx for issuing more ATM certificates; delete it when you are done. Everything expires in 90 days.
    Never use these for production: a real PKI issues production certificates (docs\SECURITY.md).
.EXAMPLE
    .\New-Atm360DevCertificates.ps1 -ServerName atm360-dev.example.local -TerminalId DN200V-LAB01 -OutputPath C:\ATM360\certs -WithRogue
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ServerName,
    [string[]]$TerminalId = @('DN200V-LAB01'),
    [Parameter(Mandatory)][string]$OutputPath,
    [string[]]$ExtraServerNames = @('localhost', '127.0.0.1'),
    [int]$Days = 90,
    [switch]$WithRogue
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$rsaPad = [Security.Cryptography.RSASignaturePadding]::Pkcs1
$sha = [Security.Cryptography.HashAlgorithmName]::SHA256
New-Item -ItemType Directory -Force -Path $OutputPath | Out-Null
function New-Password { $b = New-Object byte[] 18; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); ([Convert]::ToBase64String($b) -replace '[^A-Za-z0-9]', 'x') + 'Aa1!' }
function New-Ca([string]$Cn) {
    $k = [Security.Cryptography.RSA]::Create(3072)
    $r = New-Object Security.Cryptography.X509Certificates.CertificateRequest("CN=$Cn", $k, $sha, $rsaPad)
    $r.CertificateExtensions.Add((New-Object Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($true, $false, 0, $true)))
    $r.CertificateExtensions.Add((New-Object Security.Cryptography.X509Certificates.X509KeyUsageExtension(([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign -bor [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::CrlSign), $true)))
    $r.CertificateExtensions.Add((New-Object Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension($r.PublicKey, $false)))
    $r.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddDays($Days))
}
function New-Leaf($Ca, [string]$Subject, [string]$Eku, [string[]]$San) {
    $k = [Security.Cryptography.RSA]::Create(2048)
    $r = New-Object Security.Cryptography.X509Certificates.CertificateRequest($Subject, $k, $sha, $rsaPad)
    $r.CertificateExtensions.Add((New-Object Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($false, $false, 0, $true)))
    $r.CertificateExtensions.Add((New-Object Security.Cryptography.X509Certificates.X509KeyUsageExtension(([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature -bor [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment), $true)))
    $oids = New-Object Security.Cryptography.OidCollection; [void]$oids.Add((New-Object Security.Cryptography.Oid($Eku)))
    $r.CertificateExtensions.Add((New-Object Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension($oids, $true)))
    if ($San) {
        $b = New-Object Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder
        foreach ($s in $San) { $ip = $null; if ([Net.IPAddress]::TryParse($s, [ref]$ip)) { $b.AddIpAddress($ip) } else { $b.AddDnsName($s) } }
        $r.CertificateExtensions.Add($b.Build())
    }
    $serial = New-Object byte[] 12; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($serial); $serial[0] = $serial[0] -band 0x7F
    $gen = [Security.Cryptography.X509Certificates.X509SignatureGenerator]::CreateForRSA([Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Ca), $rsaPad)
    $pub = $r.Create($Ca.SubjectName, $gen, [DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddDays($Days), $serial)
    [Security.Cryptography.X509Certificates.RSACertificateExtensions]::CopyWithPrivateKey($pub, $k)
}
function Save-Pfx($Cert, [string]$Path, [string]$Password) { [IO.File]::WriteAllBytes($Path, $Cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $Password)) }
function Save-Crt($Cert, [string]$Path) { [IO.File]::WriteAllText($Path, "-----BEGIN CERTIFICATE-----`n" + [Convert]::ToBase64String($Cert.RawData, 'InsertLineBreaks') + "`n-----END CERTIFICATE-----`n") }

$pw = [ordered]@{}
$ca = New-Ca 'ATM360 DEV CA (not for production)'
Save-Crt $ca (Join-Path $OutputPath 'dev-ca.crt'); $pw['dev-ca.pfx'] = New-Password; Save-Pfx $ca (Join-Path $OutputPath 'dev-ca.pfx') $pw['dev-ca.pfx']
$srv = New-Leaf $ca "CN=$ServerName" '1.3.6.1.5.5.7.3.1' (@($ServerName) + $ExtraServerNames | Select-Object -Unique)
$pw['server.pfx'] = New-Password; Save-Pfx $srv (Join-Path $OutputPath 'server.pfx') $pw['server.pfx']
foreach ($t in $TerminalId) {
    if ($t.Length -gt 32) { throw "TerminalId '$t' is longer than 32 characters." }
    $c = New-Leaf $ca "CN=$t" '1.3.6.1.5.5.7.3.2' @()
    $pw["client-$t.pfx"] = New-Password; Save-Pfx $c (Join-Path $OutputPath "client-$t.pfx") $pw["client-$t.pfx"]
    if ($WithRogue) {
        $rogueCa = New-Ca 'Rogue CA (negative test)'
        $rc = New-Leaf $rogueCa "CN=$t" '1.3.6.1.5.5.7.3.2' @()
        $pw["rogue-$t.pfx"] = New-Password; Save-Pfx $rc (Join-Path $OutputPath "rogue-$t.pfx") $pw["rogue-$t.pfx"]
    }
}
$pw.GetEnumerator() | ForEach-Object { '{0}={1}' -f $_.Key, $_.Value } | Set-Content -LiteralPath (Join-Path $OutputPath 'passwords.txt') -Encoding ascii
if ($IsWindows -or $PSVersionTable.PSVersion.Major -lt 6) {
    try { & icacls (Join-Path $OutputPath 'passwords.txt') /inheritance:r /grant:r "$($env:USERNAME):(R,W)" | Out-Null } catch { Write-Warning 'Could not restrict passwords.txt; do it by hand.' }
} else { chmod 600 (Join-Path $OutputPath 'passwords.txt') }
Write-Host "[ATM360] DEV certificates written to $OutputPath. Server certificate thumbprint: $($srv.Thumbprint). Keep passwords.txt private and delete it after import."
