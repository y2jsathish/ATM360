#Requires -Version 5.1
<#
.SYNOPSIS
    Installs or upgrades the ATM360 server sites on one IIS server: the user site (API, SignalR hub, alerting, health scoring, status projection, remote
    operations and fleet management when enabled) and/or the agent site (ATM ingest, mutual TLS).

.DESCRIPTION
    Idempotent. Every run creates an immutable release folder <SitesRoot>\<site>\releases\<version> from the package, writes the site configuration beside it
    (<SitesRoot>\<site>\config), validates that configuration against the production rules, and only then points IIS at the new release and recycles the pool.
    The previous release stays on disk, so Rollback-Atm360Server.ps1 is a path change and a recycle, not a reinstall.
    It does NOT touch the database (use deploy\database\Deploy-Database.ps1 first: schema upgrades are additive, so the old release keeps working against
    the new schema), does not request or create certificates, and holds no secrets.
    Order for an upgrade (see RUNBOOK): back up the database, upgrade it, run this script on each user-site node one at a time, then the agent site last.
    -DryRun prints the plan and changes nothing. NOT RUN on a Windows server by the environment that wrote it.

.PARAMETER Site
    User, Agent or Both. Both is for a lab or a single-server pilot; production uses separate servers in separate network zones.
.EXAMPLE
    .\Install-Atm360Server.ps1 -PackagePath D:\drop\ATM360-server-1.0.0 -Site User -Environment Production -ParametersFile ..\environments\production.parameters.json `
        -UserHost atm360.example.bank -UserCertThumbprint <40 hex> -UserPoolIdentity 'CORP\svc-atm360-user$'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][ValidateSet('User', 'Agent', 'Both')][string]$Site,
    [Parameter(Mandatory)][ValidateSet('Lab', 'Uat', 'Production')][string]$Environment,
    [Parameter(Mandatory)][string]$ParametersFile,
    [string]$UserHost, [string]$UserCertThumbprint, [string]$UserPoolIdentity,
    [string]$AgentHost, [string]$AgentCertThumbprint, [string]$AgentPoolIdentity,
    [string]$SitesRoot = 'D:\ATM360\sites',
    [string]$NodeName = $env:COMPUTERNAME,
    [int]$KeepReleases = 3,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_ServerCommon.ps1')
$sites = if ($Site -eq 'Both') { 'User', 'Agent' } else { , $Site }
$par = Get-Content -LiteralPath $ParametersFile -Raw | ConvertFrom-Json
if ($par.Environment -ne $Environment) { throw "The parameters file is for '$($par.Environment)', not '$Environment'." }
$version = (Get-Content -LiteralPath (Join-Path $PackagePath 'VERSION') -Raw).Trim()
$examples = $PSScriptRoot   # the example appsettings files ship in the scripts folder of the package

# 1. validate everything before any change
$configs = @{}; $fails = 0
foreach ($s in $sites) {
    $hostName = if ($s -eq 'User') { $UserHost } else { $AgentHost }; $thumb = if ($s -eq 'User') { $UserCertThumbprint } else { $AgentCertThumbprint }; $ident = if ($s -eq 'User') { $UserPoolIdentity } else { $AgentPoolIdentity }
    if (-not $hostName -or -not $thumb -or -not $ident) { throw "$s site needs -${s}Host, -${s}CertThumbprint and -${s}PoolIdentity (a gMSA such as CORP\svc-atm360-user`$)." }
    if ($ident -match '(?i)^(NT AUTHORITY|IIS APPPOOL|LocalSystem)') { throw "$s pool identity '$ident' is not a dedicated account. Use a gMSA; never share one between the sites." }
    $configs[$s] = New-SiteConfiguration -Site $s -Parameters $par -ExamplesRoot $examples -NodeName $NodeName
    $fails += Write-Results (Test-SiteConfiguration -Site $s -Json $configs[$s] -Environment $Environment -MultiNode:($par.UserNodes -gt 1))
}
if ($Site -eq 'Both' -and $UserPoolIdentity -eq $AgentPoolIdentity) { throw 'The two sites must use different pool identities (Phase 15: separate database logins).' }
if ($fails -gt 0) { throw "The configuration breaks $fails production rule(s). Nothing was changed. Fix the parameters file." }
if ($DryRun) {
    foreach ($s in $sites) {
        Step "[$s] ensure IIS features: Web-Server, Web-WebSockets, Web-Http-Logging, Web-Cert-Auth, Web-Filtering; check the ASP.NET Core Hosting Bundle (AspNetCoreModuleV2)" -DryRun
        Step "[$s] release $SitesRoot\$s\releases\$version from $PackagePath\app; config -> $SitesRoot\$s\config\appsettings.Production.json" -DryRun
        Step "[$s] app pool ATM360-$s (No Managed Code, gMSA, AlwaysRunning, idle timeout 0 for User, ASPNETCORE_ENVIRONMENT=Production), site ATM360-$s, https binding only, certificate from LocalMachine\My" -DryRun
        Step "[$s] SSL: $(if ($s -eq 'Agent') { 'Require SSL + Require client certificate' } else { 'Require SSL, ignore client certificates' }); WebSockets on; remove X-Powered-By; add HSTS" -DryRun
        Step "[$s] point site at the release, recycle, wait for /health/ready; keep $KeepReleases releases" -DryRun
    }
    return
}

# 2. install
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
Import-Module WebAdministration
foreach ($f in 'Web-Server', 'Web-WebSockets', 'Web-Http-Logging', 'Web-Cert-Auth', 'Web-Filtering') { if (-not (Get-WindowsFeature $f).Installed) { Step "Installing Windows feature $f"; Install-WindowsFeature $f | Out-Null } }
if (-not (Get-WebGlobalModule -Name AspNetCoreModuleV2 -ErrorAction SilentlyContinue)) { throw 'The ASP.NET Core Hosting Bundle (.NET 10) is not installed. Install it, then run IIS reset and this script again.' }

foreach ($s in $sites) {
    $hostName = if ($s -eq 'User') { $UserHost } else { $AgentHost }; $thumb = $(if ($s -eq 'User') { $UserCertThumbprint } else { $AgentCertThumbprint }) -replace '\s', ''; $ident = if ($s -eq 'User') { $UserPoolIdentity } else { $AgentPoolIdentity }
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $thumb.ToUpper() | Select-Object -First 1
    if (-not $cert) { throw "Certificate $thumb is not in LocalMachine\My on this server." }
    if ($cert.NotAfter -lt (Get-Date).AddDays(30)) { Write-Warning "The $s site certificate expires on $($cert.NotAfter.ToString('yyyy-MM-dd'))." }
    $root = Join-Path $SitesRoot $s; $release = Join-Path $root "releases\$version"; $cfgDir = Join-Path $root 'config'
    New-Item -ItemType Directory -Force -Path $release, $cfgDir | Out-Null
    Step "[$s] copying release $version"
    Copy-Item -Path (Join-Path $PackagePath 'app\*') -Destination $release -Recurse -Force
    Set-Content -LiteralPath (Join-Path $cfgDir 'appsettings.Production.json') -Value $configs[$s] -Encoding utf8
    Copy-Item (Join-Path $cfgDir 'appsettings.Production.json') -Destination $release -Force
    $logDir = (Join-Path $par.LogRoot "$($s)Site"); New-Item -ItemType Directory -Force -Path $logDir | Out-Null
    & icacls.exe $logDir /inheritance:r /grant:r 'NT AUTHORITY\SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' "${ident}:(OI)(CI)M" | Out-Null
    & icacls.exe $release /grant:r "${ident}:(OI)(CI)RX" | Out-Null

    $pool = "ATM360-$s"; $site = "ATM360-$s"
    if (-not (Test-Path "IIS:\AppPools\$pool")) { New-WebAppPool -Name $pool | Out-Null }
    Set-ItemProperty "IIS:\AppPools\$pool" -Name managedRuntimeVersion -Value ''
    Set-ItemProperty "IIS:\AppPools\$pool" -Name startMode -Value 'AlwaysRunning'
    Set-ItemProperty "IIS:\AppPools\$pool" -Name processModel -Value @{ identityType = 'SpecificUser'; userName = $ident; password = ''; idleTimeout = $(if ($s -eq 'User') { '00:00:00' } else { '00:20:00' }) }
    Set-WebConfigurationProperty "/system.applicationHost/applicationPools/add[@name='$pool']/environmentVariables" -Name '.' -Value @{ name = 'ASPNETCORE_ENVIRONMENT'; value = 'Production' } -ErrorAction SilentlyContinue
    if (-not (Test-Path "IIS:\Sites\$site")) { New-Website -Name $site -PhysicalPath $release -ApplicationPool $pool -Ssl -Port 443 -HostHeader $hostName -SslFlags 1 | Out-Null }
    else { Set-ItemProperty "IIS:\Sites\$site" -Name physicalPath -Value $release }
    $binding = Get-WebBinding -Name $site -Protocol https | Select-Object -First 1
    if (-not $binding.certificateHash) { $binding.AddSslCertificate($thumb, 'My') }
    Get-WebBinding -Name $site -Protocol http -ErrorAction SilentlyContinue | Remove-WebBinding
    $flags = if ($s -eq 'Agent') { 'Ssl,SslNegotiateCert,SslRequireCert' } else { 'Ssl' }
    Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $site -Filter 'system.webServer/security/access' -Name sslFlags -Value $flags
    Set-WebConfigurationProperty -PSPath "IIS:\Sites\$site" -Filter 'system.webServer/webSocket' -Name enabled -Value $true
    Remove-WebConfigurationProperty -PSPath "IIS:\Sites\$site" -Filter 'system.webServer/httpProtocol/customHeaders' -Name '.' -AtElement @{ name = 'X-Powered-By' } -ErrorAction SilentlyContinue
    Add-WebConfigurationProperty -PSPath "IIS:\Sites\$site" -Filter 'system.webServer/httpProtocol/customHeaders' -Name '.' -Value @{ name = 'Strict-Transport-Security'; value = 'max-age=31536000' } -ErrorAction SilentlyContinue
    Restart-WebAppPool $pool
    Step "[$s] now serving release $version"
    Get-ChildItem (Join-Path $root 'releases') -Directory | Sort-Object CreationTime -Descending | Select-Object -Skip $KeepReleases | Remove-Item -Recurse -Force
}
Step 'Done. Run Verify-Atm360Server.ps1 next. For the agent site the probe needs a client certificate (-ProbeCertificateThumbprint).'
