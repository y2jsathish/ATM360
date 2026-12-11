#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only production-hardening and health check for an ATM360 server. Exit code 0 = no FAIL, 1 = at least one FAIL.
.DESCRIPTION
    Configuration (every mode): each site's appsettings.Production.json against the production rules (Test-SiteConfiguration).
    IIS and host (default): application pools (No Managed Code, dedicated identity, separate per site, AlwaysRunning), site bindings (HTTPS only), SSL flags
    (agent: require client certificate; user: ignore), WebSockets, certificate presence and expiry, TLS 1.0/1.1 disabled (WARN), and health probes.
    -ConfigOnly checks only the configuration files, so it also runs on a build agent or a developer machine.
    The agent site requires a client certificate even for /health, so probe it with -ProbeCertificateThumbprint (a certificate from the same CA, for example CN=LB-PROBE).
    Not run on a Windows server by the environment that wrote it: the IIS checks are unverified.
#>
[CmdletBinding()]
param(
    [ValidateSet('User', 'Agent', 'Both')][string]$Site = 'Both',
    [ValidateSet('Lab', 'Uat', 'Production')][string]$Environment = 'Production',
    [string]$SitesRoot = 'D:\ATM360\sites',
    [string]$UserConfig, [string]$AgentConfig,
    [switch]$MultiNode, [switch]$ConfigOnly,
    [string]$UserUrl, [string]$AgentUrl, [string]$ProbeCertificateThumbprint,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_ServerCommon.ps1')
$r = New-Object System.Collections.Generic.List[object]
function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }
$sites = if ($Site -eq 'Both') { 'User', 'Agent' } else { , $Site }

foreach ($s in $sites) {
    $path = if ($s -eq 'User' -and $UserConfig) { $UserConfig } elseif ($s -eq 'Agent' -and $AgentConfig) { $AgentConfig } else { Join-Path $SitesRoot "$s\config\appsettings.Production.json" }
    if (-not (Test-Path -LiteralPath $path)) { Add "$s-CFG" $false "No configuration at $path."; continue }
    foreach ($x in Test-SiteConfiguration -Site $s -Json (Get-Content -LiteralPath $path -Raw) -Environment $Environment -MultiNode:$MultiNode) { $r.Add($x) }
}

if (-not $ConfigOnly) {
    if (-not (Get-Module -ListAvailable WebAdministration)) { Add 'IIS-000' $false 'The WebAdministration module is not available (is this a Windows server with IIS?).' }
    else {
        Import-Module WebAdministration
        $idents = @{}
        foreach ($s in $sites) {
            $pool = "ATM360-$s"; $site = "ATM360-$s"
            if (-not (Test-Path "IIS:\AppPools\$pool") -or -not (Test-Path "IIS:\Sites\$site")) { Add "$s-IIS-000" $false "Pool or site $pool is missing."; continue }
            $p = Get-Item "IIS:\AppPools\$pool"
            Add "$s-IIS-001" ($p.managedRuntimeVersion -eq '') 'Application pool is "No Managed Code".'
            Add "$s-IIS-002" ($p.processModel.identityType -eq 'SpecificUser') "Pool runs as a dedicated account ($($p.processModel.userName))."
            $idents[$s] = $p.processModel.userName
            Add "$s-IIS-003" ($p.startMode -eq 'AlwaysRunning') 'Pool starts AlwaysRunning (no cold first request for ATMs or dashboards).'
            if ($s -eq 'User') { Add "$s-IIS-004" ($p.processModel.idleTimeout -eq [TimeSpan]::Zero) 'Pool idle time-out is disabled (dashboard WebSockets are not recycled).' }
            $b = @(Get-WebBinding -Name $site)
            Add "$s-IIS-005" (@($b | Where-Object protocol -eq 'http').Count -eq 0 -and @($b | Where-Object protocol -eq 'https').Count -ge 1) 'HTTPS binding only; no plain HTTP binding.'
            $flags = [string](Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $site -Filter 'system.webServer/security/access' -Name sslFlags)
            if ($s -eq 'Agent') { Add "$s-IIS-006" ($flags -match 'SslRequireCert') 'Client certificate is required.' } else { Add "$s-IIS-006" ($flags -match 'Ssl' -and $flags -notmatch 'SslRequireCert') 'SSL required, client certificates not required.' }
            $hash = ($b | Where-Object protocol -eq 'https' | Select-Object -First 1).certificateHash
            $c = if ($hash) { Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $hash | Select-Object -First 1 }
            Add "$s-CERT-001" ([bool]$c -and $c.NotAfter -gt (Get-Date).AddDays(30)) $(if ($c) { "Site certificate expires $($c.NotAfter.ToString('yyyy-MM-dd')) (needs more than 30 days)." } else { 'No certificate bound.' })
        }
        if ($idents.Count -eq 2) { Add 'IIS-007' ($idents['User'] -ne $idents['Agent']) 'The two sites use different pool identities.' }
        foreach ($proto in 'TLS 1.0', 'TLS 1.1') {
            $k = "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\$proto\Server"
            $en = (Get-ItemProperty $k -ErrorAction SilentlyContinue).Enabled
            Add "TLS-$($proto.Replace(' ', ''))" ($null -ne $en -and $en -eq 0) "$proto is disabled for servers (Set-TlsHardening.ps1)." -Warn
        }
    }
    foreach ($pr in @(@{ S = 'User'; U = $UserUrl }, @{ S = 'Agent'; U = $AgentUrl })) {
        if (-not $pr.U -or $pr.S -notin $sites) { continue }
        foreach ($path in 'live', 'ready') {
            try {
                $args = @{ Uri = ($pr.U.TrimEnd('/') + "/health/$path"); UseBasicParsing = $true; TimeoutSec = 10 }
                if ($ProbeCertificateThumbprint) { $args.Certificate = Get-ChildItem Cert:\LocalMachine\My, Cert:\CurrentUser\My | Where-Object Thumbprint -eq $ProbeCertificateThumbprint.ToUpper() | Select-Object -First 1 }
                $resp = Invoke-WebRequest @args; Add "$($pr.S)-HEALTH-$path" ($resp.StatusCode -eq 200) "/health/$path answered $($resp.StatusCode)."
            } catch { Add "$($pr.S)-HEALTH-$path" $false "/health/$path failed: $($_.Exception.Message)" }
        }
    }
}
if ($Json) { $r | ConvertTo-Json } else { $f = Write-Results $r; Write-Host $(if ($f) { "$f check(s) FAILED." } else { 'All checks passed.' }) }
if (@($r | Where-Object Status -eq 'FAIL').Count -gt 0) { exit 1 }
