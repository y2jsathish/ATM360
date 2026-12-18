#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only verification of the IIS-hosted ATM360 Web portal. Changes nothing. Exit code 0 only if every FAIL-level check passes.

.DESCRIPTION
    Checks IIS (pool, site, binding, certificate, WebSockets, Hosting Bundle), the portal over HTTPS (health, headers, anonymous redirect), the ATM360 API it depends on,
    that the existing AgentSite / UserSite endpoints and the WPF dashboard's API are untouched (listening only, never changed), that the logs hold no bearer token,
    and, when a token is supplied, that the API answers and the live hub negotiates. With -WatchHeartbeatSeconds it polls one ATM and reports whether its last heartbeat moved.

    Pass the token through an environment variable, never on a command line that is logged:  -ApiToken $env:ATM360_TOKEN
    The script never prints the token.

.EXAMPLE
    .\Verify-ATM360WebIIS.ps1 -HostName desktop-8fpju0l -ApiBaseUrl https://desktop-8fpju0l:5002/ -ApiToken $env:ATM360_TOKEN -Terminal DN200V-LAB01 -WatchHeartbeatSeconds 90
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HostName,
    [Parameter(Mandatory)][string]$ApiBaseUrl,
    [int]$Port = 5003,
    [string]$InstallRoot = 'C:\ATM360',
    [string]$ApiToken,
    [string]$Terminal,
    [int]$WatchHeartbeatSeconds = 0,
    [string]$Json
)
$ErrorActionPreference = 'Stop'
$name = 'ATM360-Web'
$base = "https://${HostName}:$Port"
$apiBase = $ApiBaseUrl.TrimEnd('/')
$results = New-Object System.Collections.Generic.List[object]
function Check([string]$Id, [bool]$Ok, [string]$Detail, [switch]$Warn) { $results.Add([pscustomobject]@{ Id = $Id; Status = $(if ($Ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $Detail }) }
function Get-Raw([string]$Url, [hashtable]$Headers = @{}, [string]$Method = 'GET') {
    try { Invoke-WebRequest -UseBasicParsing -Uri $Url -Headers $Headers -Method $Method -MaximumRedirection 0 -TimeoutSec 15 -ErrorAction Stop }
    catch { if ($_.Exception.Response) { $_.Exception.Response } else { $null } }
}
function Code($r) { if ($r) { [int]$r.StatusCode } else { 0 } }

# ---- IIS ---------------------------------------------------------------------------------------------------------------------------------------
$haveIis = [bool](Get-Module -ListAvailable WebAdministration)
Check 'IIS-001' $haveIis 'The IIS management module (WebAdministration) is available.'
if ($haveIis) {
    Import-Module WebAdministration
    $pool = Get-Item "IIS:\AppPools\$name" -ErrorAction SilentlyContinue
    Check 'IIS-002' ($pool -and $pool.State -eq 'Started') "Application pool $name is $(if ($pool) { $pool.State } else { 'missing' })."
    if ($pool) {
        Check 'IIS-003' ($pool.managedRuntimeVersion -eq '') 'Pool uses No Managed Code.'
        Check 'IIS-004' ($pool.startMode -eq 'AlwaysRunning') "Pool startMode is $($pool.startMode) (AlwaysRunning keeps the live feed warm)." -Warn
        Check 'IIS-005' ($pool.processModel.identityType -eq 'ApplicationPoolIdentity') "Pool identity is $($pool.processModel.identityType) (ApplicationPoolIdentity is the least-privilege default)." -Warn
        $rec = $pool.recycling.periodicRestart.time
        Check 'IIS-006' ($true) "Periodic recycle every $rec. A recycle drops live circuits; the portal reconnects and reloads from the API." -Warn
    }
    $site = Get-Website -Name $name -ErrorAction SilentlyContinue
    Check 'IIS-007' ($site -and $site.State -eq 'Started') "Site $name is $(if ($site) { $site.State } else { 'missing' })."
    $b = if ($site) { @(Get-WebBinding -Name $name -Protocol https) } else { @() }
    Check 'IIS-008' ($b.Count -ge 1 -and ($b | Where-Object { $_.bindingInformation -match ":${Port}:" })) "HTTPS binding on port $Port : $(($b | ForEach-Object { $_.bindingInformation }) -join ', ')."
    Check 'IIS-009' (-not (Get-WebBinding -Name $name -Protocol http -ErrorAction SilentlyContinue)) 'No plain HTTP binding on the portal site.'
    $ws = $false
    if (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue) { $ws = [bool](Get-WindowsFeature Web-WebSockets -ErrorAction SilentlyContinue | Where-Object Installed) }
    if (-not $ws -and (Get-Command Get-WindowsOptionalFeature -ErrorAction SilentlyContinue)) { $ws = [bool](Get-WindowsOptionalFeature -Online -FeatureName IIS-WebSockets -ErrorAction SilentlyContinue | Where-Object State -eq 'Enabled') }
    Check 'IIS-010' $ws 'IIS WebSocket Protocol is enabled (Blazor and SignalR need it).'
    Check 'IIS-011' (Test-Path "$env:ProgramFiles\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll") 'ASP.NET Core Hosting Bundle (ANCM V2) is installed.'
    $envVars = @((Get-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter "system.applicationHost/applicationPools/add[@name='$name']/environmentVariables/add" -ErrorAction SilentlyContinue) | ForEach-Object { $_.name })
    Check 'IIS-012' ($envVars -contains 'Portal__Api__BaseUrl' -and $envVars -contains 'AllowedHosts') "App pool environment variables are set ($($envVars.Count) entries; values are not printed)."
    $hasToken = $envVars -contains 'ATM360_TOKEN'
    Check 'IIS-013' (-not $hasToken) 'No DEV token is stored in the app pool (a token in the pool means DEV mode: lab only, never production).' -Warn
}

# ---- certificate -------------------------------------------------------------------------------------------------------------------------------
$cert = Get-ChildItem Cert:\LocalMachine\My -ErrorAction SilentlyContinue | Where-Object { $_.Subject -like "*$HostName*" -or ($_.DnsNameList.Unicode -contains $HostName) } | Sort-Object NotAfter -Descending | Select-Object -First 1
Check 'CERT-001' ($cert -and $cert.NotAfter -gt (Get-Date).AddDays(14)) "Server certificate for $HostName expires $(if ($cert) { $cert.NotAfter.ToString('yyyy-MM-dd') } else { 'n/a (not found)' })."
if ($cert) { Check 'CERT-002' ($cert.HasPrivateKey) 'The certificate has a private key on this machine.' }

# ---- the portal over HTTPS ---------------------------------------------------------------------------------------------------------------------
$h = Get-Raw "$base/healthz"
Check 'WEB-001' ((Code $h) -eq 200) "GET /healthz returned $(Code $h). Certificate validation is ON, so this also proves the certificate and name match."
$a = Get-Raw "$base/"
Check 'WEB-002' ((Code $a) -in 301, 302, 303, 307, 308) "Anonymous GET / is redirected to sign-in (got $(Code $a)), not served."
if ($h -and $h.Headers) {
    $hs = $h.Headers
    Check 'WEB-003' ($hs['X-Content-Type-Options'] -eq 'nosniff' -and $hs['X-Frame-Options'] -eq 'DENY') 'nosniff and X-Frame-Options DENY are set.'
    Check 'WEB-004' ([string]$hs['Content-Security-Policy'] -match "frame-ancestors 'none'") 'Content-Security-Policy is set.'
}
$plain = Get-Raw ("http://${HostName}:$Port/healthz")
Check 'WEB-005' ($null -eq $plain -or (Code $plain) -ne 200) 'The portal port does not answer plain HTTP with data.'

# ---- the API the portal depends on, and the services it must not disturb ----------------------------------------------------------------------
$ready = Get-Raw "$apiBase/health/ready"
Check 'API-001' ((Code $ready) -eq 200) "ATM360 API /health/ready returned $(Code $ready) (non-200 usually means the API cannot reach SQL Server)."
foreach ($p in 5001, 5002) {
    $l = Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue
    Check "PORT-$p" ([bool]$l) "Existing ATM360 endpoint on port $p is listening (this script only looks)." -Warn
}
foreach ($svc in Get-Service -Name 'ATM360*' -ErrorAction SilentlyContinue) { Check "SVC-$($svc.Name)" ($svc.Status -eq 'Running') "Existing service $($svc.Name) is $($svc.Status) (not touched)." -Warn }

# ---- logs hold no bearer token -----------------------------------------------------------------------------------------------------------------
$logDir = Join-Path $InstallRoot 'web-iis\logs'
if (Test-Path $logDir) {
    $hit = Get-ChildItem $logDir -File -ErrorAction SilentlyContinue | Select-String -Pattern 'eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}' -List -ErrorAction SilentlyContinue
    Check 'LOG-001' (-not $hit) "No JWT-shaped string in $logDir$(if ($hit) { ' (first match in ' + $hit[0].Filename + ')' })."
}
else { Check 'LOG-001' $false "Log folder $logDir does not exist yet." -Warn }

# ---- with a token: upstream data, live hub, heartbeat movement ---------------------------------------------------------------------------------
if ($ApiToken) {
    $hdr = @{ Authorization = "Bearer $ApiToken" }
    $sum = Get-Raw "$apiBase/api/v1/fleet/summary" $hdr
    Check 'DATA-001' ((Code $sum) -eq 200) "GET /api/v1/fleet/summary returned $(Code $sum)."
    $neg = Get-Raw "$apiBase/hubs/dashboard/negotiate?negotiateVersion=1" $hdr 'POST'
    Check 'LIVE-001' ((Code $neg) -eq 200) "SignalR hub negotiate returned $(Code $neg)."
    if ($Terminal) {
        $atm = Get-Raw "$apiBase/api/v1/atms/$([uri]::EscapeDataString($Terminal))" $hdr
        Check 'DATA-002' ((Code $atm) -eq 200) "ATM $Terminal is returned by the API ($(Code $atm))."
        if ((Code $atm) -eq 200) {
            $d = ($atm.Content | ConvertFrom-Json)
            Check 'DATA-003' (@($d.devices).Count -ge 1) "ATM $Terminal reports $(@($d.devices).Count) device(s): $((@($d.devices) | ForEach-Object { $_.logicalName }) -join ', ')."
            $before = $d.summary.lastSeenUtc
            if ($WatchHeartbeatSeconds -gt 0) {
                Start-Sleep -Seconds $WatchHeartbeatSeconds
                $d2 = ((Get-Raw "$apiBase/api/v1/atms/$([uri]::EscapeDataString($Terminal))" $hdr).Content | ConvertFrom-Json)
                Check 'LIVE-002' ($d2.summary.lastSeenUtc -ne $before) "Heartbeat of $Terminal moved within $WatchHeartbeatSeconds s ($before -> $($d2.summary.lastSeenUtc))." -Warn
            }
        }
    }
}
else { Check 'DATA-001' $false 'Skipped upstream data, hub and heartbeat checks: no -ApiToken supplied.' -Warn }

$results | Format-Table -AutoSize | Out-String | Write-Host
$fail = @($results | Where-Object Status -eq 'FAIL').Count
Write-Host "Result: $(@($results | Where-Object Status -eq 'PASS').Count) pass, $(@($results | Where-Object Status -eq 'WARN').Count) warn, $fail fail."
if ($Json) { $results | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $Json -Encoding UTF8 }
exit $(if ($fail) { 1 } else { 0 })
