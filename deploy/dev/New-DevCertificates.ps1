#Requires -Version 5.1
<#
.SYNOPSIS
    Creates development certificates: a local test CA, a localhost server certificate, and one client certificate per simulated terminal (CN = TerminalId).

.DESCRIPTION
    DEVELOPMENT ONLY. The CA key sits next to the certificates in the (git-ignored) output folder, protected only by a throw-away password. Never
    trust this CA on a machine that is not yours, never copy these files to a lab or production machine, and never reuse them there. Lab and production
    use the CA process in docs/architecture/PHASE-15-DEPLOYMENT-GUIDE.md section 6.
    Output (default deploy\dev\.local\certs): ca.cer, ca.pfx, server.pfx, terminals\<TerminalId>.pfx, password.txt. The terminal files are named the way the
    simulator expects (Simulator:CertificateDirectory). Works on Windows PowerShell 5.1 and PowerShell 7.
.PARAMETER Trust
    Also imports ca.cer into CurrentUser\Root so the API's chain validation accepts the terminals. Windows shows a confirmation prompt. Remove it again with -Untrust.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '.local\certs'),
    [string[]]$TerminalId = @('SIM00001', 'SIM00002', 'SIM00003'),
    [int]$ValidDays = 90,
    [string]$Password,
    [switch]$Trust,
    [switch]$Untrust
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$X = 'System.Security.Cryptography.X509Certificates'

if ($Untrust) {
    $ca = Join-Path $OutputDirectory 'ca.cer'
    if (-not (Test-Path -LiteralPath $ca)) { throw "No $ca to remove." }
    $thumb = (New-Object "$X.X509Certificate2" -ArgumentList (Resolve-Path -LiteralPath $ca).Path).Thumbprint
    Get-ChildItem Cert:\CurrentUser\Root | Where-Object Thumbprint -eq $thumb | Remove-Item
    Write-Host "[ATM360] Removed the development CA ($thumb) from CurrentUser\Root."
    return
}

New-Item -ItemType Directory -Force -Path $OutputDirectory, (Join-Path $OutputDirectory 'terminals') | Out-Null
if (-not $Password) {
    $bytes = New-Object byte[] 24; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $Password = [Convert]::ToBase64String($bytes).Replace('+', 'a').Replace('/', 'b').Replace('=', 'c')
}
$notBefore = [DateTimeOffset]::UtcNow.AddMinutes(-5)
$notAfter = $notBefore.AddDays($ValidDays)

function New-Key { [Security.Cryptography.RSA]::Create(2048) }
function New-Request($subject, $key) {
    New-Object "$X.CertificateRequest" -ArgumentList $subject, $key, ([Security.Cryptography.HashAlgorithmName]::SHA256), ([Security.Cryptography.RSASignaturePadding]::Pkcs1)
}
function New-Serial { $b = New-Object byte[] 12; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); $b[0] = $b[0] -band 0x7F; $b }
function Save-Pfx($cert, $path) { [IO.File]::WriteAllBytes($path, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $Password)) }

# CA
$caKey = New-Key
$caReq = New-Request 'CN=ATM360 DEV ONLY Test CA' $caKey
$caReq.CertificateExtensions.Add((New-Object "$X.X509BasicConstraintsExtension" -ArgumentList $true, $true, 1, $true))
$caReq.CertificateExtensions.Add((New-Object "$X.X509KeyUsageExtension" -ArgumentList ([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign -bor [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::CrlSign), $true))
$caCert = $caReq.CreateSelfSigned($notBefore, $notAfter)
Save-Pfx $caCert (Join-Path $OutputDirectory 'ca.pfx')
[IO.File]::WriteAllBytes((Join-Path $OutputDirectory 'ca.cer'), $caCert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))

function New-Leaf($subject, $eku, $san) {
    $key = New-Key
    $req = New-Request $subject $key
    $req.CertificateExtensions.Add((New-Object "$X.X509BasicConstraintsExtension" -ArgumentList $false, $false, 0, $true))
    $req.CertificateExtensions.Add((New-Object "$X.X509KeyUsageExtension" -ArgumentList ([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature -bor [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment), $true))
    $oids = New-Object Security.Cryptography.OidCollection; [void]$oids.Add((New-Object Security.Cryptography.Oid -ArgumentList $eku))
    $req.CertificateExtensions.Add((New-Object "$X.X509EnhancedKeyUsageExtension" -ArgumentList $oids, $false))
    if ($san) { $sb = New-Object "$X.SubjectAlternativeNameBuilder"; $sb.AddDnsName('localhost'); $sb.AddIpAddress([Net.IPAddress]::Loopback); $req.CertificateExtensions.Add($sb.Build()) }
    $signed = $req.Create($caCert, $notBefore, $notAfter, (New-Serial))
    [Security.Cryptography.X509Certificates.RSACertificateExtensions]::CopyWithPrivateKey($signed, $key)
}
# server (serverAuth) and terminals (clientAuth)
Save-Pfx (New-Leaf 'CN=localhost' '1.3.6.1.5.5.7.3.1' $true) (Join-Path $OutputDirectory 'server.pfx')
foreach ($t in $TerminalId) { Save-Pfx (New-Leaf "CN=$t" '1.3.6.1.5.5.7.3.2' $false) (Join-Path $OutputDirectory "terminals\$t.pfx") }
Set-Content -LiteralPath (Join-Path $OutputDirectory 'password.txt') -Value $Password -Encoding ascii -NoNewline

if ($Trust) {
    if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) { Write-Warning 'Trusting the CA is only automated on Windows. Add ca.cer to your OS trust store by hand.' }
    else { Import-Certificate -FilePath (Join-Path $OutputDirectory 'ca.cer') -CertStoreLocation Cert:\CurrentUser\Root | Out-Null; Write-Host '[ATM360] Development CA trusted for the current user.' }
}
Write-Host "[ATM360] Development certificates written to $OutputDirectory (valid $ValidDays days). DEV ONLY: never use these outside this machine."
