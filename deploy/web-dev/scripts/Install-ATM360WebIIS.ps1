#Requires -Version 5.1
<#
.SYNOPSIS
    Hosts the ATM360 Web portal in IIS (in-process, ASP.NET Core Module) as its own site and application pool. Idempotent; -DryRun changes nothing.

.DESCRIPTION
    Needs: IIS with the WebSockets feature, the ASP.NET Core 10 Hosting Bundle (ASP.NET Core Module V2), and a server certificate for the host name in LocalMachine\My.
    Creates ONLY: application pool 'ATM360-Web', site 'ATM360-Web' (HTTPS binding on -Port, default 5003), the folder <InstallRoot>\web-iis\<release> and a junction 'current'.
    Does NOT touch: other IIS sites or pools, ATM360-AgentSite / ATM360-UserSite (ports 5001/5002), the database, certificates (read only), or any ATM.
    DevToken mode (lab only): the DEV token is stored as an environment variable of the ATM360-Web application pool (readable by local administrators), never in a file under the site.
    Roll back with Rollback-ATM360Web.ps1 only for the service install; for IIS use: -Remove (this script) or point 'current' at the previous release (-Rollback).

    NOT EXECUTED on Windows by its author (written in a Linux container). Run -DryRun first.

.EXAMPLE
    .\Install-ATM360WebIIS.ps1 -HostName desktop-8fpju0l -ApiBaseUrl https://desktop-8fpju0l:5002/ -CaFile C:\ATM360\certs\dev-ca.crt -DevTokenFile C:\ATM360\certs\dev-token.txt -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HostName,
    [Parameter(Mandatory)][string]$ApiBaseUrl,
    [string]$PackagePath,
    [string]$InstallRoot = 'C:\ATM360',
    [int]$Port = 5003,
    [string]$CertSubject,
    [string[]]$AdditionalHost,
    [string]$CaFile,
    [string]$DevTokenFile,
    [ValidateSet('DevToken', 'Entra')][string]$AuthMode = 'DevToken',
    [string]$EntraAuthority, [string]$EntraClientId, [string]$EntraApiScope, [string]$EntraSecretEnv = 'ATM360_WEB_ENTRA_SECRET',
    [switch]$Rollback, [switch]$Remove, [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }
if (-not $CertSubject) { $CertSubject = $HostName }
$name = 'ATM360-Web'
$root = Join-Path $InstallRoot 'web-iis'
$current = Join-Path $root 'current'
function Step([string]$t) { Write-Host "[ATM360 web iis] $(if ($DryRun) { '[dry run] ' })$t" }
function Do-Step([string]$t, [scriptblock]$b) { Step $t; if (-not $DryRun) { & $b } }

if ($Port -in 5001, 5002) { throw "Port $Port belongs to the existing ATM360 server." }
if (-not $DryRun) {
    if (-not (New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run from an elevated PowerShell.' }
    Import-Module WebAdministration
}

if ($Remove) {
    Do-Step "remove site and pool '$name' (files under $root are kept)" {
        if (Get-Website -Name $name -ErrorAction SilentlyContinue) { Remove-Website -Name $name }
        if (Test-Path "IIS:\AppPools\$name") { Remove-WebAppPool -Name $name }
    }
    return
}
if ($Rollback) {
    Do-Step 'point current at the previous release and recycle the pool' {
        $rels = Get-ChildItem (Join-Path $root 'releases') -Directory | Sort-Object Name -Descending
        if ($rels.Count -lt 2) { throw 'No previous release.' }
        cmd /c rmdir "`"$current`"" | Out-Null
        New-Item -ItemType Junction -Path $current -Target $rels[1].FullName | Out-Null
        Restart-WebAppPool -Name $name
    }
    return
}

# ---- preflight --------------------------------------------------------------------------------------------------------------------------------
Step 'preflight'
if (-not (Test-Path (Join-Path $PackagePath 'app\ATM360.Web.dll'))) { throw "Package app folder not found under $PackagePath." }
if ($ApiBaseUrl -notmatch '^https://') { throw 'ApiBaseUrl must be https.' }
if ($AuthMode -eq 'DevToken' -and -not $DevTokenFile -and -not $DryRun) { throw 'DevToken mode needs -DevTokenFile.' }
if ($AuthMode -eq 'DevToken' -and $DevTokenFile -and -not $DryRun) {
    $probe = ([string](Get-Content -LiteralPath $DevTokenFile -Raw -ErrorAction SilentlyContinue)).Trim()
    if ($probe.Split('.').Count -ne 3) { throw "The DEV token file '$DevTokenFile' is empty or does not hold a JWT (three parts separated by dots). Nothing was changed." }
}
if ($AuthMode -eq 'Entra' -and -not ($EntraAuthority -and $EntraClientId -and $EntraApiScope)) { throw 'Entra mode needs -EntraAuthority, -EntraClientId and -EntraApiScope.' }
if (-not $DryRun) {
    if (-not (Test-Path "$env:ProgramFiles\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll")) { throw 'ASP.NET Core Hosting Bundle (ASP.NET Core Module V2) is not installed.' }
    $ws = $false
    if (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue) { $ws = [bool](Get-WindowsFeature Web-WebSockets -ErrorAction SilentlyContinue | Where-Object Installed) }
    if (-not $ws) { $ws = [bool](Get-WindowsOptionalFeature -Online -FeatureName IIS-WebSockets -ErrorAction SilentlyContinue | Where-Object State -eq 'Enabled') }
    if (-not $ws) { throw 'Enable the IIS WebSocket Protocol feature (Blazor and SignalR need it). Windows Server: Install-WindowsFeature Web-WebSockets. Windows 10/11: Enable-WindowsOptionalFeature -Online -FeatureName IIS-WebSockets -All.' }
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -like "*$CertSubject*" -and $_.NotAfter -gt (Get-Date) } | Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) { throw "No valid certificate like '*$CertSubject*' in LocalMachine\My." }
    $taken = Get-WebBinding | Where-Object { $_.bindingInformation -match ":${Port}:" -and $_.ItemXPath -notmatch "name='$name'" }
    if ($taken) { throw "Port $Port is already bound by another IIS site. Choose another port." }
    if (-not (Get-Website -Name $name -ErrorAction SilentlyContinue) -and (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) { throw "Port $Port is in use by another process." }
}

# ---- release ----------------------------------------------------------------------------------------------------------------------------------
$release = Join-Path $root ("releases\{0}" -f [DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))
Do-Step "copy app to $release" {
    New-Item -ItemType Directory -Force -Path $release | Out-Null
    Copy-Item (Join-Path $PackagePath 'app\*') $release -Recurse -Force
    # Kestrel endpoint settings do not apply under IIS; IIS owns the binding.
    Remove-Item (Join-Path $release 'appsettings.Development.json') -ErrorAction SilentlyContinue
}
Do-Step "switch junction $current" {
    if (Test-Path $current) { cmd /c rmdir "`"$current`"" | Out-Null }
    New-Item -ItemType Junction -Path $current -Target $release | Out-Null
}

# ---- pool and site ----------------------------------------------------------------------------------------------------------------------------
Do-Step "application pool $name (No Managed Code, ApplicationPoolIdentity, AlwaysRunning)" {
    if (-not (Test-Path "IIS:\AppPools\$name")) { New-WebAppPool -Name $name | Out-Null }
    Set-ItemProperty "IIS:\AppPools\$name" -Name managedRuntimeVersion -Value ''
    Set-ItemProperty "IIS:\AppPools\$name" -Name startMode -Value 'AlwaysRunning'
    Set-ItemProperty "IIS:\AppPools\$name" -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
    $pairs = [ordered]@{
        'ASPNETCORE_ENVIRONMENT' = $(if ($AuthMode -eq 'DevToken') { 'Development' } else { 'Production' })
        'Portal__Api__BaseUrl' = $ApiBaseUrl
        'Portal__Auth__Mode' = $AuthMode
        'AllowedHosts' = (@($HostName) + @($AdditionalHost) | Where-Object { $_ }) -join ';'
    }
    if ($CaFile) { $pairs['Portal__Api__TrustedCaFile'] = (Resolve-Path $CaFile).Path }
    if ($AuthMode -eq 'DevToken') {
        $tok = [string](Get-Content -LiteralPath $DevTokenFile -Raw -ErrorAction SilentlyContinue)
        $tok = $tok.Trim()
        if (-not $tok) { throw "The DEV token file '$DevTokenFile' is empty or unreadable. Mint a token and save it there (see the README), then run again." }
        if ($tok.Split('.').Count -ne 3) { throw 'The DEV token file does not hold a JWT.' }
        $pairs['ATM360_TOKEN'] = $tok
    }
    else {
        $pairs['Portal__Auth__Entra__Authority'] = $EntraAuthority; $pairs['Portal__Auth__Entra__ClientId'] = $EntraClientId; $pairs['Portal__Auth__Entra__ApiScope'] = $EntraApiScope
        $sec = [Environment]::GetEnvironmentVariable($EntraSecretEnv, 'Machine'); if ($sec) { $pairs['Portal__Auth__Entra__ClientSecret'] = $sec }
    }
    $filter = "system.applicationHost/applicationPools/add[@name='$name']/environmentVariables"
    foreach ($k in $pairs.Keys) {
        Remove-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $filter -Name '.' -AtElement @{ name = $k } -ErrorAction SilentlyContinue
        Add-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter $filter -Name '.' -Value @{ name = $k; value = $pairs[$k] }
    }
}
# With -AdditionalHost (e.g. an IP) the binding has no host header so any name reaches IIS; the app's AllowedHosts list still rejects every other name.
$siteHost = $HostName; $sslFlags = 1
if ($AdditionalHost) { $siteHost = ''; $sslFlags = 0 }
Do-Step "site $name on https://${HostName}:$Port, physical path $current" {
    if (-not (Get-Website -Name $name -ErrorAction SilentlyContinue)) {
        New-Website -Name $name -PhysicalPath $current -ApplicationPool $name -Port $Port -HostHeader $siteHost -Ssl -Force | Out-Null
        Remove-WebBinding -Name $name -Protocol http -ErrorAction SilentlyContinue
        Get-WebBinding -Name $name | Out-Null
    }
    else { Set-ItemProperty "IIS:\Sites\$name" -Name physicalPath -Value $current }
    $want = if ($siteHost) { "*:${Port}:$siteHost" } else { "*:${Port}:" }
    Get-WebBinding -Name $name -Protocol https | Where-Object { $_.bindingInformation -ne $want } | Remove-WebBinding
    if (-not (Get-WebBinding -Name $name -Protocol https)) { New-WebBinding -Name $name -Protocol https -Port $Port -HostHeader $siteHost -SslFlags $sslFlags }
    $b = Get-WebBinding -Name $name -Protocol https | Select-Object -First 1
    $b.AddSslCertificate($cert.Thumbprint, 'My')
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'logs') | Out-Null
    & icacls (Join-Path $root 'logs') /grant "IIS AppPool\${name}:(OI)(CI)M" | Out-Null
    if ($CaFile) { & icacls (Resolve-Path $CaFile).Path /grant "IIS AppPool\${name}:R" | Out-Null }
    Restart-WebAppPool -Name $name
    Start-Website -Name $name
}
Do-Step 'wait for /healthz' {
    $ok = $false
    for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
        Start-Sleep 2
        try { $ok = (Invoke-WebRequest -UseBasicParsing -Uri "https://${HostName}:$Port/healthz" -TimeoutSec 10).StatusCode -eq 200 } catch { }
    }
    if (-not $ok) { throw "Not healthy. Check the Windows Event Log (ASP.NET Core Module) and $root\current\logs. Roll back with -Rollback or remove with -Remove." }
    Write-Host "OK: https://${HostName}:$Port/" -ForegroundColor Green
}
