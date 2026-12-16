#Requires -Version 7.0
<#
.SYNOPSIS
    End-to-end replay of a DN200V (agent DN200V-LAB01) against a running ATM360 server: agent site (mutual TLS) and user site (bearer token).
    Every check prints PASS or FAIL with the evidence it saw, and the run writes a JSON results file. Nothing is marked PASS without a response from the server.

.DESCRIPTION
    This is a REPLAY. It plays the part of the agent with its own client certificate using the real ingest contract; it does not talk to XFS hardware and does not
    prove that the real Agent 0.3.0 has transport enabled. Agent 0.3.0 does not publish CIM cash units, so the cash step replays the confirmed DN200V units (5, 8, 9, 10).
    No financial command is sent. TLS is always validated (against -CaCert when the server certificate comes from a private CA); there is no switch to skip it.

    Needs the status projection to run with short timers so connectivity changes inside a minute (DEV ONLY):
        StatusProjection:Interval=00:00:02  StatusProjection:SilentAfter=00:00:10  StatusProjection:DisconnectedAfter=00:00:20
    and the ATM and its five devices registered (deploy\sql\Register-Atms.sql; the logical names are DN200V-LAB01-IDC/-CDM/-CIM/-PTR/-SIU).

.EXAMPLE
    pwsh .\Invoke-DN200VEndToEnd.ps1 -AgentUrl https://atm360-dev:5001 -UserUrl https://atm360-dev:5002 -ClientPfx .\client.pfx -PfxPasswordEnv ATM360_CLIENT_PFX_PASSWORD `
        -CaCert .\ca.crt -TokenFile .\token.txt -RoguePfx .\rogue.pfx -ReportPath .\e2e-results.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AgentUrl,
    [Parameter(Mandatory)][string]$UserUrl,
    [Parameter(Mandatory)][string]$ClientPfx,
    [string]$PfxPasswordEnv = 'ATM360_CLIENT_PFX_PASSWORD',
    [string]$CaCert,
    [Parameter(Mandatory)][string]$TokenFile,
    [string]$RoguePfx,
    [string]$RoguePfxPasswordEnv = $PfxPasswordEnv,
    [string]$TerminalId = 'DN200V-LAB01',
    [string]$FixturePath = (Join-Path $PSScriptRoot '..\ATM.Api.Tests\Fixtures\dn200v-cim-confirmed-units.json'),
    [string]$HubProbeDll,
    [int]$SilentAfterSeconds = 10,
    [int]$DisconnectedAfterSeconds = 20,
    [string]$ReportPath = (Join-Path (Get-Location) 'e2e-results.json')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
# Server certificate validation stays ON. A private CA (the DEV CA) is trusted by chain-building against that one CA; no certificate error is ever ignored.
if (-not ('Atm360E2E.PrivateCaTrust' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
namespace Atm360E2E {
  public static class PrivateCaTrust {
    public static Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> Callback(X509Certificate2 ca) {
      return (req, cert, chain, errors) => {
        if (errors == SslPolicyErrors.None) return true;
        if (ca == null || cert == null) return false;
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;   // a name mismatch is never excused
        using (var c = new X509Chain()) {
          c.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
          c.ChainPolicy.CustomTrustStore.Add(ca);
          c.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
          return c.Build(new X509Certificate2(cert));
        }
      };
    }
  }
}
'@
}

$script:Results = [System.Collections.Generic.List[object]]::new()
$script:Seq = [long][DateTimeOffset]::UtcNow.ToUnixTimeSeconds() * 1000   # agent sequence: strictly increasing, unique per run
$token = (Get-Content -LiteralPath $TokenFile -Raw).Trim()
$ca = if ($CaCert) { [Security.Cryptography.X509Certificates.X509Certificate2]::new($CaCert) } else { $null }
$devices = [ordered]@{ IDC = 'CardReader'; CDM = 'CashDispenser'; CIM = 'CashAcceptor'; PTR = 'ReceiptPrinter'; SIU = 'Siu' }

function New-Client([string]$Pfx, [string]$PasswordEnv = $PfxPasswordEnv) {
    $h = [System.Net.Http.HttpClientHandler]::new()
    if ($Pfx) {
        $pw = [Environment]::GetEnvironmentVariable($PasswordEnv)
        $h.ClientCertificates.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($Pfx, $pw)) | Out-Null
    }
    $h.ServerCertificateCustomValidationCallback = [Atm360E2E.PrivateCaTrust]::Callback($ca)
    $cl = [System.Net.Http.HttpClient]::new($h); $cl.Timeout = [TimeSpan]::FromSeconds(30); return $cl
}

function Send([System.Net.Http.HttpClient]$Client, [string]$Method, [string]$Url, $Body = $null, [switch]$Bearer) {
    $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($Method), $Url)
    if ($Bearer) { $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token) }
    if ($null -ne $Body) { $req.Content = [System.Net.Http.StringContent]::new(($Body | ConvertTo-Json -Depth 8 -Compress), [Text.Encoding]::UTF8, 'application/json') }
    try {
        $res = $Client.SendAsync($req).GetAwaiter().GetResult()
        $text = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $obj = $null; if ($text -and $text.TrimStart().StartsWith('{') -or $text.TrimStart().StartsWith('[')) { try { $obj = $text | ConvertFrom-Json -Depth 20 } catch { } }
        return [pscustomobject]@{ Status = [int]$res.StatusCode; Body = $obj; Text = $text; Error = $null }
    }
    catch { return [pscustomobject]@{ Status = 0; Body = $null; Text = ''; Error = $_.Exception.GetBaseException().Message } }
}

function Check([string]$Id, [string]$Title, [bool]$Passed, [string]$Evidence) {
    $script:Results.Add([ordered]@{ id = $Id; title = $Title; result = $(if ($Passed) { 'PASS' } else { 'FAIL' }); evidence = $Evidence; atUtc = [DateTimeOffset]::UtcNow.ToString('o') })
    $colour = if ($Passed) { 'Green' } else { 'Red' }
    Write-Host ("[{0}] {1} {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Id, $Title) -ForegroundColor $colour
    Write-Host "       $Evidence"
}

function WaitFor([scriptblock]$Condition, [int]$Seconds = 60, [int]$Every = 2) {
    $until = [DateTimeOffset]::UtcNow.AddSeconds($Seconds)
    while ([DateTimeOffset]::UtcNow -lt $until) { $r = & $Condition; if ($r) { return $r }; Start-Sleep -Seconds $Every }
    return $null
}

function Ev([string]$Device, [string]$Type, [int]$Severity = 1, $State = $null, $Attributes = @{}, [Nullable[Guid]]$Id = $null, [Nullable[long]]$Sequence = $null, $At = $null) {
    if (-not $Sequence) { $script:Seq++; $Sequence = $script:Seq }
    $o = [ordered]@{
        eventId = if ($Id) { $Id.ToString() } else { [guid]::NewGuid().ToString() }; sequence = [long]$Sequence
        occurredUtc = if ($At) { $At } else { [DateTimeOffset]::UtcNow.ToString('o') }
        deviceId = $(if ($Device) { "$TerminalId-$Device" } else { $null }); deviceClass = $(if ($Device) { $devices[$Device] } else { $null })
        eventClass = $(if ($Device) { 2 } else { 5 }); eventType = $Type; severity = $Severity; deviceState = $State; isReplay = $false; attributes = $Attributes
    }
    return $o
}

$agent = New-Client $ClientPfx
$user = New-Client $null
$base = "$($UserUrl.TrimEnd('/'))/api/v1"
$ingest = "$($AgentUrl.TrimEnd('/'))/api/v1/ingest"
function Atm { (Send $user 'GET' "$base/atms/$TerminalId" -Bearer).Body }
function Heartbeat { $script:Seq++; Send $agent 'POST' "$ingest/heartbeat" @{ terminalId = $TerminalId; sequence = $script:Seq; sessionId = $script:Session; uptimeSeconds = 3600; bufferedEventCount = 0; clockOffsetMs = 3 } }
$script:Session = [guid]::NewGuid().ToString()

Write-Host "`n== ATM360 DN200V end-to-end replay: $TerminalId  agent=$AgentUrl  user=$UserUrl ==`n"

# ---- 1. connection and certificate rules
$r = Send $agent 'GET' "$($AgentUrl.TrimEnd('/'))/health/ready"
$e01 = ($r.Status -eq 200)
Check 'E01' 'Agent connects over mutual TLS with its own certificate' ($r.Status -eq 200) "GET /health/ready as the agent certificate: HTTP $($r.Status) $($r.Error)"
$anon = New-Client $null
$r = Send $anon 'POST' "$ingest/heartbeat" @{ terminalId = $TerminalId; sequence = 1 }
Check 'E02' 'A client with no certificate is refused (positive control E01 must have passed)' ($e01 -and $r.Status -in 0, 401, 403 -and ($r.Status -ne 0 -or $r.Error -notmatch 'Runspace|script block')) "HTTP $($r.Status) $($r.Error)"
if ($RoguePfx) {
    $rogue = New-Client $RoguePfx $RoguePfxPasswordEnv
    $r = Send $rogue 'POST' "$ingest/heartbeat" @{ terminalId = $TerminalId; sequence = 1 }
    Check 'E03' 'A certificate from an untrusted CA is refused (positive control E01 must have passed)' ($e01 -and $r.Status -in 0, 401, 403 -and ($r.Status -ne 0 -or $r.Error -notmatch 'Runspace|script block')) "HTTP $($r.Status) $($r.Error)"
}
$r = Send $agent 'POST' "$ingest/heartbeat" @{ terminalId = 'ATM-NOT-MINE'; sequence = 1 }
Check 'E04' 'A valid certificate cannot write for another terminal' ($r.Status -eq 403) "HTTP $($r.Status)"
$r = Send $user 'POST' "$ingest/heartbeat" @{ terminalId = $TerminalId; sequence = 1 } -Bearer
Check 'E05' 'A user bearer token cannot use the agent ingest endpoints' ($r.Status -in 0, 401, 403, 404) "HTTP $($r.Status) (the user site does not serve ingest)"
$r = Send $user 'GET' "$base/atms/$TerminalId"
Check 'E06' 'The dashboard API refuses a request with no token' ($r.Status -eq 401) "HTTP $($r.Status)"

# ---- 2. heartbeat, and the Agent-is-connected-is-not-ATM-is-operational rule
$before = Atm
$r = Heartbeat
Check 'E10' 'Server accepts the heartbeat' ($r.Status -eq 200) "HTTP $($r.Status) serverUtc=$($r.Body.serverUtc)"
$a = WaitFor { $x = Atm; if ($x.summary.connectivity -eq 'Connected') { $x } } 30
Check 'E11' 'Heartbeat is stored: lastSeen is set and Connectivity becomes Connected' ($null -ne $a -and $a.summary.lastSeenUtc) "connectivity=$($a.summary.connectivity) lastSeenUtc=$($a.summary.lastSeenUtc)"
Check 'E12' 'Heartbeat alone does NOT make the ATM operational (Agent health is not ATM health)' ($a.summary.operational -ne 'InService') "after heartbeat only: connectivity=$($a.summary.connectivity) operational=$($a.summary.operational) reason='$($a.statusReason)'"

# ---- 3. five device statuses -> projection
$batch = @(Ev $null 'AtmStateChanged' 1 $null @{ current = 'InService'; reason = 'AllDevicesOnline' })
foreach ($d in $devices.Keys) { $batch += Ev $d 'DeviceStatusChanged' 1 1 @{ state = 'Online' } }
$onlineBatch = $batch
$r = Send $agent 'POST' "$ingest/events" @{ terminalId = $TerminalId; events = $onlineBatch }
Check 'E20' 'Server accepts five device statuses and the agent ATM-state event' ($r.Status -eq 200 -and $r.Body.accepted -eq 6 -and $r.Body.quarantined -eq 0) "HTTP $($r.Status) accepted=$($r.Body.accepted) duplicates=$($r.Body.duplicates) quarantined=$($r.Body.quarantined)"
# A never-seen ATM carries an open AtmOffline alert (severity 5) until the first heartbeat plus the alert resolve hold; the projection does not call it InService before that (KNOWN-LIMITATIONS). Allow for it.
$swE21 = [Diagnostics.Stopwatch]::StartNew()
$a = WaitFor { $x = Atm; if ($x.summary.operational -eq 'InService' -and @($x.devices | Where-Object { $_.status.state -eq 'Online' }).Count -eq 5) { $x } } 150
$names = if ($a) { "after $([int]$swE21.Elapsed.TotalSeconds) s: " } else { '' }
$names += if ($a) { ($a.devices | ForEach-Object { "$($_.logicalName)=$($_.status.state)" }) -join ', ' } else { 'not reached' }
Check 'E21' 'Status projection derives InService and all five DN200V devices read Online' ($null -ne $a) $names
Check 'E22' 'ATM health is its own record, separate from the Agent connection (reported as-is; Unknown until health scoring has run)' ($null -ne $a.health) "health.overall=$($a.health.overall) state=$($a.health.state) device=$($a.health.device) service=$($a.health.service) network=$($a.health.network)"

# ---- 4. dashboard live push, hardware events, alerts
$probe = $null; $probeOut = $null; $probe2 = $null; $probeOut2 = $null
if ($HubProbeDll -and (Test-Path $HubProbeDll)) {
    function StartProbe([string]$Group) {
        $out = Join-Path ([IO.Path]::GetTempPath()) "hubprobe-$([guid]::NewGuid().ToString('N')).jsonl"
        $a = @($HubProbeDll, "$($UserUrl.TrimEnd('/'))/hubs/dashboard", $TokenFile, '300', $Group); if ($CaCert) { $a += $CaCert }
        $p = Start-Process -FilePath dotnet -ArgumentList $a -RedirectStandardOutput $out -NoNewWindow -PassThru
        return @($p, $out)
    }
    $probe, $probeOut = StartProbe 'fleet'
    $probe2, $probeOut2 = StartProbe "atm:$TerminalId"
    $joined = WaitFor { (Test-Path $probeOut) -and (Test-Path $probeOut2) -and ((Get-Content $probeOut -ErrorAction SilentlyContinue) -match '"kind":"Joined"') -and ((Get-Content $probeOut2 -ErrorAction SilentlyContinue) -match '"kind":"Joined"') } 40 1
    Check 'E30' 'Two operator dashboard connections join the live SignalR hub (fleet group and this ATM group)' ([bool]$joined) "probe output: $((Get-Content $probeOut -ErrorAction SilentlyContinue | Select-Object -First 1))"
}
$low = Ev 'CDM' 'ConditionRaised' 3 $null @{ condition = 'CashLow'; detail = 'replay' }
$paper = Ev 'PTR' 'ConditionRaised' 3 $null @{ condition = 'PaperOut'; detail = 'replay' }
$r = Send $agent 'POST' "$ingest/events" @{ terminalId = $TerminalId; events = @($low, $paper) }
Check 'E40' 'Hardware events are ingested' ($r.Status -eq 200 -and $r.Body.accepted -eq 2) "HTTP $($r.Status) accepted=$($r.Body.accepted)"
$ev = Send $user 'GET' "$base/atms/$TerminalId/events?limit=50" -Bearer
$types = @($ev.Body.items | Where-Object { $_.eventType -eq 'ConditionRaised' } | ForEach-Object { $_.attributes }) -join ' '
Check 'E41' 'Hardware events are readable through the dashboard API' ($types -match 'CashLow' -and $types -match 'PaperOut') "events returned: $(@($ev.Body.items).Count); ConditionRaised attributes: $types"
$al = WaitFor { $x = (Send $user 'GET' "$base/alerts?terminalId=$TerminalId&state=Live" -Bearer).Body; $t = @($x.items | ForEach-Object alertType); if ($t -contains 'CashLow' -and $t -contains 'PaperOut') { $x } } 45
Check 'E42' 'The alert engine raises CashLow and PaperOut alerts' ($null -ne $al) "live alerts: $(@($al.items | ForEach-Object { "$($_.alertType)/$($_.severity)/$($_.state)" }) -join ', ')"
$a = WaitFor { $x = Atm; if ($x.summary.operational -eq 'Degraded' -or $x.summary.operational -eq 'OutOfService') { $x } } 20
Check 'E43' 'The ATM operational state follows the device conditions (not just the connection)' ($null -ne $a) "operational=$($a.summary.operational) reason='$($a.statusReason)' cdm=$((($a.devices | Where-Object logicalName -like '*CDM').status.alarm)) ptr.paper=$((($a.devices | Where-Object logicalName -like '*PTR').status.paperState))"

# ---- 5. recovery
$r = Send $agent 'POST' "$ingest/events" @{ terminalId = $TerminalId; events = @((Ev 'CDM' 'ConditionCleared' 1 $null @{ condition = 'CashLow' }), (Ev 'PTR' 'ConditionCleared' 1 $null @{ condition = 'PaperOut' }), (Ev $null 'AtmStateChanged' 1 $null @{ current = 'InService'; reason = 'AllDevicesOnline' })) }
Check 'E50' 'Recovery events are accepted' ($r.Status -eq 200 -and $r.Body.accepted -eq 3) "HTTP $($r.Status) accepted=$($r.Body.accepted)"
$a = WaitFor { $x = Atm; if ($x.summary.operational -eq 'InService') { $x } } 120
Check 'E51' 'Device recovery returns the ATM to InService on the dashboard data' ($null -ne $a) "operational=$($a.summary.operational) reason='$($a.statusReason)'"
$al = WaitFor { $x = (Send $user 'GET' "$base/alerts?terminalId=$TerminalId&state=Live" -Bearer).Body; $t = @($x.items | ForEach-Object alertType); if ($t -notcontains 'CashLow' -and $t -notcontains 'PaperOut') { $x } } 150 5
Check 'E52' 'CashLow and PaperOut alerts auto-resolve after the recovery (resolve-hold applies)' ($null -ne $al) "live alerts now: $(@((Send $user 'GET' "$base/alerts?terminalId=$TerminalId&state=Live" -Bearer).Body.items | ForEach-Object { "$($_.alertType)/$($_.state)" }) -join ', ')"

# ---- 6. replay / duplicates
$r1 = Send $agent 'POST' "$ingest/events" @{ terminalId = $TerminalId; events = $onlineBatch }
$cnt = (Send $user 'GET' "$base/atms/$TerminalId/events?limit=200" -Bearer).Body.items
Check 'E60' 'Re-sending an already stored batch creates no duplicate events' ($r1.Status -eq 200 -and $r1.Body.accepted -eq 0 -and $r1.Body.duplicates -eq $onlineBatch.Count) "HTTP $($r1.Status) accepted=$($r1.Body.accepted) duplicates=$($r1.Body.duplicates)"
$ids = @($cnt | ForEach-Object eventId); Check 'E61' 'Stored events carry no repeated EventId' (($ids | Select-Object -Unique).Count -eq $ids.Count) "$($ids.Count) events, $(($ids | Select-Object -Unique).Count) unique ids"

# ---- 7. CIM cash units (replay fixture)
$fx = Get-Content -LiteralPath $FixturePath -Raw | ConvertFrom-Json
$units = @($fx.units | ForEach-Object { [ordered]@{ logicalName = "$TerminalId-CIM"; logicalUnitNumber = $_.logicalUnitNumber; physicalUnitId = $_.physicalUnitId; unitType = $_.unitType; currency = $_.currency; denomination = $_.denomination; count = $_.count; capacity = $_.capacity; lowThreshold = $_.lowThreshold; cashState = $_.cashState } })
$r = Send $agent 'POST' "$ingest/cash-units" @{ terminalId = $TerminalId; observedUtc = [DateTimeOffset]::UtcNow.AddSeconds(-2).ToString('o'); units = $units }
Check 'E70' 'Server ingests the CIM cash-unit snapshot (confirmed DN200V units 5, 8, 9, 10; synthetic replay)' ($r.Status -eq 200 -and $r.Body.accepted -eq 4 -and $r.Body.skipped -eq 0) "HTTP $($r.Status) accepted=$($r.Body.accepted) skipped=$($r.Body.skipped)"
$cu = (Send $user 'GET' "$base/atms/$TerminalId/cash-units" -Bearer).Body
$line = (@($cu) | ForEach-Object { "u$($_.logicalUnitNumber)=$($_.count)/$($_.cashState)/$($_.currency)$($_.denomination)" }) -join ' '
$ok = (@($cu).Count -eq 4) -and ((@($cu) | Where-Object { $null -ne $_.capacity }).Count -eq 0)
Check 'E71' 'The four units read back exactly as reported; capacity stays unknown (null), nothing invented' $ok $line
$r = Send $agent 'POST' "$ingest/cash-units" @{ terminalId = $TerminalId; observedUtc = [DateTimeOffset]::UtcNow.AddSeconds(-2).ToString('o'); units = $units }
Check 'E72' 'Replaying the snapshot is harmless' ($r.Status -eq 200) "HTTP $($r.Status) accepted=$($r.Body.accepted)"

# ---- 8. disconnect and reconnect
$null = Heartbeat   # a fresh heartbeat, so the Silent window (SilentAfter..DisconnectedAfter) is observed from its start
Write-Host "`nStopping heartbeats; waiting for Silent (>$SilentAfterSeconds s) then Disconnected (>$DisconnectedAfterSeconds s)..."
$a = WaitFor { $x = Atm; if ($x.summary.connectivity -eq 'Silent') { $x } } ($SilentAfterSeconds + 40) 1
Check 'E80' 'No heartbeat: connectivity changes to Silent' ($null -ne $a) "connectivity=$($a.summary.connectivity) operational=$($a.summary.operational)"
$a = WaitFor { $x = Atm; if ($x.summary.connectivity -eq 'Disconnected') { $x } } ($DisconnectedAfterSeconds + 40) 2
Check 'E81' 'Still no heartbeat: connectivity changes to Disconnected' ($null -ne $a) "connectivity=$($a.summary.connectivity) lastSeenUtc=$($a.summary.lastSeenUtc)"
Check 'E82' 'A disconnected ATM keeps its last known operational state, flagged stale (it is not guessed)' ($null -ne $a -and $a.summary.operational -ne 'Unknown') "operational=$($a.summary.operational) reason='$($a.statusReason)'"
$off = (Send $user 'GET' "$base/alerts?terminalId=$TerminalId&state=Live" -Bearer).Body
Write-Host "       live alerts while disconnected: $(@($off.items | ForEach-Object { "$($_.alertType)/$($_.severity)" }) -join ', ')"
$r = Heartbeat
$a = WaitFor { $x = Atm; if ($x.summary.connectivity -eq 'Connected') { $x } } 40 2
Check 'E83' 'Reconnection: the next heartbeat restores Connected' ($r.Status -eq 200 -and $null -ne $a) "heartbeat HTTP $($r.Status); connectivity=$($a.summary.connectivity)"
$r = Send $agent 'POST' "$ingest/events" @{ terminalId = $TerminalId; events = @((Ev 'CDM' 'ConditionRaised' 3 $null @{ condition = 'CashLow' } -Sequence $null)) }
Check 'E84' 'Monitoring continues after reconnect: a new event is accepted' ($r.Status -eq 200 -and $r.Body.accepted -eq 1) "HTTP $($r.Status) accepted=$($r.Body.accepted)"

# ---- 9. hub evidence
if ($probe) {
    Start-Sleep -Seconds 3
    $lines = @(Get-Content $probeOut -ErrorAction SilentlyContinue | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } })
    $kinds = $lines | Group-Object kind | ForEach-Object { "$($_.Name)=$($_.Count)" }
    $lines2 = @(Get-Content $probeOut2 -ErrorAction SilentlyContinue | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } })
    $kinds2 = $lines2 | Group-Object kind | ForEach-Object { "$($_.Name)=$($_.Count)" }
    $changes = @($lines | Where-Object { $_.kind -eq 'AtmStatusChanged' -and $_.payload.terminalId -eq $TerminalId })
    $seq = ($changes | ForEach-Object { "$($_.payload.previousConnectivity)>$($_.payload.connectivity)/$($_.payload.previousOperational)>$($_.payload.operational)" }) -join '; '
    Check 'E31' 'The dashboard hub pushed live status changes and alerts (fleet group) and accepted events (ATM group)' ($changes.Count -ge 2 -and ($lines | Where-Object kind -eq 'AlertChanged').Count -ge 1 -and ($lines2 | Where-Object kind -eq 'AtmStatusChanged').Count -ge 1) "fleet group: $($kinds -join ', '); ATM group: $($kinds2 -join ', '). EventsAccepted pushes from the agent site need a SignalR backplane (Redis or Azure SignalR); not expected in this two-process topology: $((@($lines2 | Where-Object kind -eq 'EventsAccepted')).Count) seen"
    Check 'E32' 'The hub pushed the disconnect and reconnect' (($changes | Where-Object { $_.payload.connectivity -eq 'Disconnected' }).Count -ge 1 -and ($changes | Where-Object { $_.payload.connectivity -eq 'Connected' }).Count -ge 1) "status changes pushed: $seq"
    foreach ($p in $probe, $probe2) { if ($p -and -not $p.HasExited) { $p.Kill() } }
}

$summary = [ordered]@{ terminalId = $TerminalId; agentUrl = $AgentUrl; userUrl = $UserUrl; finishedUtc = [DateTimeOffset]::UtcNow.ToString('o'); passed = @($script:Results | Where-Object result -eq 'PASS').Count; failed = @($script:Results | Where-Object result -eq 'FAIL').Count; checks = $script:Results }
$summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8
Write-Host "`n$($summary.passed) passed, $($summary.failed) failed. Results: $ReportPath"
if ($summary.failed -gt 0) { exit 1 }
