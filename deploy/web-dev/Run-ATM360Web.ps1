#Requires -Version 5.1
<#
.SYNOPSIS
    Runs the ATM360 Web portal in this console (no service, no install). Ctrl+C stops it. For quick DEV and lab use only.
.DESCRIPTION
    Starts app\ATM360.Web.exe over HTTPS using a server certificate already in LocalMachine\My (or CurrentUser\My), with DEV-token sign-in.
    It changes nothing on the machine: no service, no registry, no certificates, no firewall. Nothing is written except the portal's own console output.
.PARAMETER ApiBaseUrl   The ATM360 user API. Default https://desktop-8fpju0l:5002/
.PARAMETER CertSubject  Subject (or part of it) of the certificate to use for HTTPS. Default: this computer's name.
.PARAMETER TokenFile    Text file holding a DEV bearer token. If omitted, $env:ATM360_TOKEN is used, otherwise you are prompted (input hidden).
.PARAMETER CaFile       Optional DEV CA certificate (.crt/.pem) so the portal trusts the API certificate without disabling validation.
.PARAMETER Port         Default 5003. 5001 and 5002 are refused (existing ATM360 servers).
.EXAMPLE
    .\Run-ATM360Web.ps1 -CaFile C:\ATM360\certs\dev-ca.crt
#>
[CmdletBinding()]
param(
    [string]$ApiBaseUrl = 'https://desktop-8fpju0l:5002/',
    [string]$CertSubject = $env:COMPUTERNAME,
    [string]$TokenFile,
    [string]$CaFile,
    [int]$Port = 5003
)
$ErrorActionPreference = 'Stop'
$root = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
$exe = Join-Path $root 'app\ATM360.Web.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $root 'ATM360.Web.exe' }
if (-not (Test-Path $exe)) { throw "ATM360.Web.exe not found next to this script (looked in app\ and here)." }
if ($Port -in 5001, 5002) { throw "Port $Port belongs to the existing ATM360 server. Use another port." }
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) { throw "Port $Port is already in use." }
if (-not (Get-ChildItem 'C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App' -Directory -ErrorAction SilentlyContinue | Where-Object Name -like '10.*')) {
    throw 'ASP.NET Core 10 runtime is not installed. Install the .NET 10 ASP.NET Core Runtime (Hosting Bundle) first.'
}

$cert = Get-ChildItem Cert:\LocalMachine\My, Cert:\CurrentUser\My -ErrorAction SilentlyContinue |
    Where-Object { $_.Subject -like "*$CertSubject*" -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } | Sort-Object NotAfter -Descending | Select-Object -First 1
if (-not $cert) { throw "No valid certificate with a private key and subject like '*$CertSubject*' in LocalMachine\My or CurrentUser\My. Pass -CertSubject." }
$store = if ($cert.PSParentPath -like '*LocalMachine*') { 'LocalMachine' } else { 'CurrentUser' }

if ($TokenFile) { $token = (Get-Content -LiteralPath $TokenFile -Raw).Trim() }
elseif ($env:ATM360_TOKEN) { $token = $env:ATM360_TOKEN }
else {
    $sec = Read-Host 'Paste the DEV bearer token (hidden)' -AsSecureString
    $token = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
}
if (-not $token -or $token.Split('.').Count -ne 3) { throw 'That is not a JWT. Mint a DEV token the same way you do for the WPF dashboard.' }

# Everything is passed as process environment variables: nothing is written to disk.
$env:ASPNETCORE_ENVIRONMENT = 'Development'          # required for DevToken mode; the portal refuses it in any other environment
$env:ATM360_TOKEN = $token
$env:Portal__Auth__Mode = 'DevToken'
$env:Portal__Api__BaseUrl = $ApiBaseUrl
if ($CaFile) { $env:Portal__Api__TrustedCaFile = (Resolve-Path $CaFile).Path }
$env:Kestrel__Endpoints__Https__Url = "https://*:$Port"
$env:Kestrel__Endpoints__Https__Certificate__Subject = $cert.GetNameInfo('SimpleName', $false)
$env:Kestrel__Endpoints__Https__Certificate__Store = 'My'
$env:Kestrel__Endpoints__Https__Certificate__Location = $store
$env:AllowedHosts = '*'

Write-Host "ATM360 Web: https://$($cert.GetNameInfo('DnsName', $false)):$Port/   (API $ApiBaseUrl)   Ctrl+C to stop" -ForegroundColor Green
Set-Location (Split-Path $exe -Parent)
& $exe
