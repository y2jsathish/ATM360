#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only check that the User site (5002) serves the new routes. Sends GET requests only; changes nothing.
.DESCRIPTION
    Without a token: /health/ready must be 200 and each new route must answer 401 (it exists, it wants a sign-in). 404 means the old API is still running.
    With -ApiToken (a Viewer-or-better token; the value is never printed): the new read endpoints must answer 200, except /ingest/quarantine which needs the Supervisor role
    and the optional database grant (503 with a message naming Grant-QuarantineRead.sql is the expected answer until that grant is approved and applied).
    The server certificate is validated normally. If the DEV CA is not trusted on this machine, pass -CaCert.
#>
[CmdletBinding()]
param([string]$HostName = [Environment]::MachineName, [int]$UserPort = 5002, [string]$ApiToken, [string]$CaCert)
$ErrorActionPreference = 'Stop'
$base = "https://${HostName}:$UserPort"
$fail = 0
function Result([string]$state, [string]$text) { $c = @{ PASS = 'Green'; FAIL = 'Red'; INFO = 'Yellow' }[$state]; Write-Host ("{0,-5} {1}" -f $state, $text) -ForegroundColor $c; if ($state -eq 'FAIL') { $script:fail++ } }
function Get-Status([string]$path, [string]$token) {
    $h = @{}; if ($token) { $h['Authorization'] = "Bearer $token" }
    try { $r = Invoke-WebRequest -Uri "$base$path" -Headers $h -UseBasicParsing -TimeoutSec 15; return [int]$r.StatusCode }
    catch { if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode } else { throw } }
}
$ok = Get-Status '/health/ready' $null
if ($ok -eq 200) { Result PASS '/health/ready 200' } else { Result FAIL "/health/ready answered $ok" }
$routes = '/api/v1/devices', '/api/v1/events', '/api/v1/fleet/trends', '/api/v1/analytics/fault-trend', '/api/v1/ingest/quarantine'
foreach ($p in $routes) {
    $s = Get-Status $p $null
    if ($s -in 401, 403) { Result PASS "$p exists (anonymous answer $s)" } elseif ($s -eq 404) { Result FAIL "$p is 404: the OLD API is still running" } else { Result INFO "$p anonymous answer $s" }
}
if ($ApiToken) {
    foreach ($p in '/api/v1/devices?pageSize=1', '/api/v1/events?limit=1', '/api/v1/fleet/trends', '/api/v1/analytics/fault-trend', '/api/v1/atms?pageSize=1&sort=terminal') {
        $s = Get-Status $p $ApiToken
        if ($s -eq 200) { Result PASS "$p 200" } else { Result FAIL "$p answered $s" }
    }
    $q = Get-Status '/api/v1/ingest/quarantine?pageSize=1' $ApiToken
    if ($q -eq 200) { Result PASS '/ingest/quarantine 200 (the optional grant is applied)' } elseif ($q -eq 503) { Result INFO '/ingest/quarantine 503: the optional read grant is not applied (expected until approved)' } elseif ($q -eq 403) { Result INFO '/ingest/quarantine 403: the token is not Supervisor' } else { Result FAIL "/ingest/quarantine answered $q" }
} else { Result INFO 'No -ApiToken: authenticated routes were not checked.' }
if ($fail) { Write-Host "$fail check(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'No check failed.' -ForegroundColor Green }
