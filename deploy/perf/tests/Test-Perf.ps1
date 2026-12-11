#Requires -Version 5.1
<# Offline tests for the performance validation package: profiles, capacity model, threshold evaluation, metric merge, dry runs. Run: pwsh -NoProfile -File Test-Perf.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Throws([scriptblock]$Body, [string]$Like) { try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }; throw 'did not throw' }
. (Join-Path $root '_PerfCommon.ps1')

Test 'Every scenario has a profile that covers its fleet with whole processes of at most 1,000 ATMs' {
    foreach ($s in '1', '10', '100', '1000', '10000') {
        $p = Get-PerfProfile $s
        if ($p.AtmsPerProcess * $p.Processes -lt $p.Atms) { throw "$s does not cover the fleet" }
        if ($p.AtmsPerProcess -gt 1000) { throw "$s has more than 1,000 ATMs per process" }
        if ($p.Rounds * $p.IntervalSeconds -lt $p.DurationMinutes * 60) { throw "$s rounds do not cover the duration" }
    }
    Throws { Get-PerfProfile '5' } '*not one of*'
}
Test 'Capacity model gives the documented figures' {
    $m = Get-CapacityModel -Atms 10000 -EventsPerAtmPerHour 0.5
    if ($m.HeartbeatsPerSecond -ne 333.33) { throw "heartbeats $($m.HeartbeatsPerSecond)" }
    if ($m.EventRowsPerDay -ne 120000) { throw "rows $($m.EventRowsPerDay)" }
    if ($m.DeviceRowsInProjectionCycle -ne 60000) { throw 'projection rows' }
    if ((Get-CapacityModel -Atms 1000 -Operators 1000).UserNodesForOperators -ne 1) { throw 'operators per node' }
    Throws { Get-CapacityModel -Atms 0 } '*at least 1*'
}
Test 'Evaluation: pass, fail, not run and not applicable are told apart' {
    $m = @{ EventBatchFailures = 0; HeartbeatFailures = 0; Quarantined = 0; AcceptedMinusSent = 0; IngestP95Ms = 2500; ReconciliationMismatches = 0 }
    $r = Test-PerfResult -Measured $m -NotApplicable @('FailoverResumeSeconds')
    if (($r | Where-Object Id -eq 'P-001').Status -ne 'PASS') { throw 'P-001' }
    if (($r | Where-Object Id -eq 'P-005').Status -ne 'FAIL') { throw 'p95 over 2 s should fail' }
    if (($r | Where-Object Id -eq 'P-008').Status -ne 'NOT RUN') { throw 'unmeasured criterion must be NOT RUN' }
    if (($r | Where-Object Id -eq 'P-014').Status -ne 'N/A') { throw 'N/A not honoured' }
}
Test 'Every threshold says where it came from' {
    foreach ($t in Get-PerfThresholds) { if (-not $t.Source) { throw "$($t.Id) has no source" } }
    if (@(Get-PerfThresholds | Where-Object Source -eq 'proposed').Count -lt 1) { throw 'proposed values not marked' }
}
Test 'Merging simulator metrics sums counts and takes the worst latency' {
    $a = [pscustomobject]@{ EventsSent = 10; EventsAccepted = 10; Duplicates = 0; Quarantined = 0; EventBatchFailures = 0; HeartbeatFailures = 1; P95Ms = 100; P99Ms = 200 }
    $b = [pscustomobject]@{ EventsSent = 5; EventsAccepted = 4; Duplicates = 0; Quarantined = 1; EventBatchFailures = 2; HeartbeatFailures = 0; P95Ms = 900; P99Ms = 400 }
    $m = Merge-SimulatorMetrics @($a, $b)
    if ($m.EventsSent -ne 15 -or $m.EventBatchFailures -ne 2 -or $m.HeartbeatFailures -ne 1) { throw 'sums wrong' }
    if ($m.AcceptedMinusSent -ne -1) { throw 'accepted minus sent' }
    if ($m.IngestP95Ms -ne 900 -or $m.IngestP99Ms -ne 400) { throw 'latency must be the worst, not an average' }
}
Test 'Dry runs print the plan and send nothing' {
    $o = (& (Join-Path $root 'Invoke-PerfScenario.ps1') -Scenario 10000 -SimulatorUrls (1..10 | ForEach-Object { "http://sim$_`:5099" }) -Phase Run -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in '/sim/run', 'rounds=240', 'stagger 60', 'report.json') { if ($o -notmatch [regex]::Escape($n)) { throw "plan lacks $n" } }
    $o = (& (Join-Path $root 'Invoke-PerfScenario.ps1') -Scenario 100 -SimulatorUrls http://sim1:5099 -Phase Prepare -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($o -notmatch 'provision\.sql' -or $o -notmatch 'LAB database') { throw 'prepare plan incomplete' }
    Throws { & (Join-Path $root 'Invoke-PerfScenario.ps1') -Scenario 10000 -SimulatorUrls http://one:5099 -Phase Run -DryRun } '*needs 10 simulator*'
}
if ($fail) { Write-Host "$fail test(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'All tests passed.' }
