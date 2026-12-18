#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only verification of an installed ATM360 Web portal. Exit code 0 only if every FAIL-level check passes. Changes nothing.

.PARAMETER ApiToken  Optional DEV or real bearer token. With it the script also calls /api/v1/fleet/summary on the ATM360 API directly to prove the portal's upstream works.
                     Pass it through an environment variable, e.g. -ApiToken $env:ATM360_TOKEN. It is never printed or logged.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ParametersFile, [string]$InstallRoot = 'C:\ATM360', [string]$ApiToken)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_WebCommon.ps1')
$par = Read-Json $ParametersFile
$base = "https://{0}:{1}" -f $par.HostName, $par.WebPort
$results = New-Object System.Collections.Generic.List[object]
function Check([string]$Id, [bool]$Ok, [string]$Detail, [switch]$Warn) { $results.Add([pscustomobject]@{ Id = $Id; Status = $(if ($Ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $Detail }) }
function Get-Raw([string]$Url, [hashtable]$Headers = @{}) {
    try { Invoke-WebRequest -UseBasicParsing -Uri $Url -Headers $Headers -MaximumRedirection 0 -TimeoutSec 10 -ErrorAction Stop }
    catch { if ($_.Exception.Response) { $_.Exception.Response } else { $null } }
}

$s = Get-Service $script:WebService -ErrorAction SilentlyContinue
Check 'SVC-001' ($s -and $s.Status -eq 'Running') "Service $($script:WebService) is $(if ($s) { $s.Status } else { 'not installed' })."
foreach ($p in $script:ProtectedServices) { $o = Get-Service $p -ErrorAction SilentlyContinue; Check "SVC-$p" ($null -eq $o -or $o.Status -eq 'Running') "Existing service $p is $(if ($o) { $o.Status } else { 'not present' }) (this script never changes it)." -Warn }
$state = Join-Path $InstallRoot 'web\install-state.json'
Check 'STATE-001' (Test-Path $state) 'install-state.json exists.'

$h = Get-Raw "$base/healthz"
$code = if ($h) { [int]$h.StatusCode } else { 0 }
Check 'WEB-001' ($code -eq 200) "GET /healthz returned $code (certificate validation is on, so this also proves the certificate matches $($par.HostName))."
$a = Get-Raw "$base/"
$ac = if ($a) { [int]$a.StatusCode } else { 0 }
Check 'WEB-002' ($ac -in 301, 302, 303, 307, 308) "Anonymous GET / is redirected to sign-in (got $ac), not served."
if ($h -and $h.Headers) {
    $hs = $h.Headers
    Check 'WEB-003' ($hs['X-Content-Type-Options'] -eq 'nosniff' -and $hs['X-Frame-Options'] -eq 'DENY') 'nosniff and X-Frame-Options DENY are set.'
    Check 'WEB-004' ([string]$hs['Content-Security-Policy'] -match "frame-ancestors 'none'") 'Content-Security-Policy is set.'
}
$http = Get-Raw ("http://{0}:{1}/healthz" -f $par.HostName, $par.WebPort)
Check 'WEB-005' ($null -eq $http -or [int]$http.StatusCode -ne 200) 'The web port does not answer plain HTTP with data.'

$api = Get-Raw (([string]$par.ApiBaseUrl).TrimEnd('/') + '/health/ready')
$apiCode = if ($api) { [int]$api.StatusCode } else { 0 }
Check 'API-001' ($apiCode -eq 200) "ATM360 API /health/ready returned $apiCode (a non-200 usually means the API cannot reach its database)."
if ($ApiToken) {
    $f = Get-Raw (([string]$par.ApiBaseUrl).TrimEnd('/') + '/api/v1/fleet/summary') @{ Authorization = "Bearer $ApiToken" }
    $fc = if ($f) { [int]$f.StatusCode } else { 0 }
    Check 'API-002' ($fc -eq 200) "GET /api/v1/fleet/summary with the supplied token returned $fc."
}
else { Check 'API-002' $false 'Skipped: no -ApiToken supplied.' -Warn }

$cert = Get-ChildItem Cert:\LocalMachine\My -ErrorAction SilentlyContinue | Where-Object { $_.Subject -like "*$($par.ServerCertSubject)*" } | Sort-Object NotAfter -Descending | Select-Object -First 1
Check 'CERT-001' ($cert -and $cert.NotAfter -gt (Get-Date).AddDays(14)) "Server certificate expires $(if ($cert) { $cert.NotAfter.ToString('yyyy-MM-dd') } else { 'n/a' })."
if (Test-Path $state) { $st = Read-Json $state; Check 'STATE-002' (Test-Path (Join-Path $InstallRoot 'web\current')) "current release: $($st.release)" }
$cfg = Join-Path $InstallRoot 'web\current\appsettings.Production.json'
if (Test-Path $cfg) { $raw = Get-Content $cfg -Raw; Check 'CFG-001' ($raw -notmatch '(?i)"(client)?secret"\s*:\s*"[^"]+"|password|signingkey') 'Rendered configuration holds no secret.' }

$results | Format-Table -AutoSize | Out-String | Write-Host
$fail = @($results | Where-Object Status -eq 'FAIL').Count
Write-Host "Result: $(@($results | Where-Object Status -eq 'PASS').Count) pass, $(@($results | Where-Object Status -eq 'WARN').Count) warn, $fail fail."
exit $(if ($fail) { 1 } else { 0 })
