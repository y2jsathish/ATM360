# Shared, testable helpers for the performance validation package. Dot-source: . "$PSScriptRoot\_PerfCommon.ps1". Pure functions: they run in offline tests.
Set-StrictMode -Version Latest

# Load profiles. The simulator heartbeats and polls at the Agent's own default interval (30 s), so N simulated ATMs put the same steady load on the server as N real ones.
# ChaosFaultsPerAtmPerHour is an ASSUMPTION (how often an ATM raises a fault); replace it with the rate measured at the pilot. One simulator process handles up to 1,000 ATMs.
$script:Profiles = [ordered]@{
    '1'     = @{ Atms = 1;     Processes = 1;  Parallelism = 1;  IntervalSeconds = 30; DurationMinutes = 10;  StaggerSeconds = 0;  ChaosFaultsPerAtmPerHour = 1.0; Purpose = 'Smoke: one ATM through the real path, every scenario once' }
    '10'    = @{ Atms = 10;    Processes = 1;  Parallelism = 4;  IntervalSeconds = 30; DurationMinutes = 15;  StaggerSeconds = 0;  ChaosFaultsPerAtmPerHour = 1.0; Purpose = 'Pilot-sized: first dashboard, alerts and projection with a handful of ATMs' }
    '100'   = @{ Atms = 100;   Processes = 1;  Parallelism = 16; IntervalSeconds = 30; DurationMinutes = 30;  StaggerSeconds = 0;  ChaosFaultsPerAtmPerHour = 1.0; Purpose = 'Lab fleet: reconciliation of every device and ATM against the simulator' }
    '1000'  = @{ Atms = 1000;  Processes = 1;  Parallelism = 32; IntervalSeconds = 30; DurationMinutes = 60;  StaggerSeconds = 0;  ChaosFaultsPerAtmPerHour = 1.0; Purpose = 'Stress: the largest run already made in-process (15C), now against a real server' }
    '10000' = @{ Atms = 10000; Processes = 10; Parallelism = 32; IntervalSeconds = 30; DurationMinutes = 120; StaggerSeconds = 60; ChaosFaultsPerAtmPerHour = 0.5; Purpose = 'Target fleet: ten simulator processes of 1,000 ATMs, started a minute apart, through two or more user nodes' }
}

# Pass criteria. Source says where each came from; 'proposed' means no earlier document fixed it and you should confirm it before the first formal run.
# Limit semantics: Max = measured value must not exceed it; Min = must reach it; Equal = must equal.
$script:Thresholds = @(
    @{ Id = 'P-001'; Metric = 'EventBatchFailures';       Op = 'Max';   Limit = 0;     Source = 'Phase 15C: zero failed batches' }
    @{ Id = 'P-002'; Metric = 'HeartbeatFailures';        Op = 'Max';   Limit = 0;     Source = 'Phase 15C pass criteria' }
    @{ Id = 'P-003'; Metric = 'Quarantined';              Op = 'Max';   Limit = 0;     Source = 'Phase 15C: zero quarantined' }
    @{ Id = 'P-004'; Metric = 'AcceptedMinusSent';        Op = 'Equal'; Limit = 0;     Source = 'Phase 15C: accepted equals sent (duplicates are counted separately)' }
    @{ Id = 'P-005'; Metric = 'IngestP95Ms';              Op = 'Max';   Limit = 2000;  Source = 'Large-scale checklist 04: delivery p95 under 2 s' }
    @{ Id = 'P-006'; Metric = 'IngestP99Ms';              Op = 'Max';   Limit = 5000;  Source = 'proposed' }
    @{ Id = 'P-007'; Metric = 'ReconciliationMismatches'; Op = 'Max';   Limit = 0;     Source = 'Phase 15C: reconciliation clean' }
    @{ Id = 'P-008'; Metric = 'ProjectionCycleSeconds';   Op = 'Max';   Limit = 10;    Source = 'proposed (10,000 ATMs measured 0.9 s steady on one local node, 9C)' }
    @{ Id = 'P-009'; Metric = 'ProjectionFirstCycleSeconds'; Op = 'Max'; Limit = 60;   Source = 'proposed (10,000 ATMs measured 12.7 s first cycle, 9C)' }
    @{ Id = 'P-010'; Metric = 'ApiReadP95Ms';             Op = 'Max';   Limit = 500;   Source = 'proposed: fleet list and ATM detail with the run in progress' }
    @{ Id = 'P-011'; Metric = 'SignalRDeliveryP95Ms';     Op = 'Max';   Limit = 2000;  Source = 'Large-scale checklist 04: delivery p95 under 2 s with synthetic load' }
    @{ Id = 'P-012'; Metric = 'SqlCpuPercentMax';         Op = 'Max';   Limit = 70;    Source = 'proposed: headroom for peaks and maintenance' }
    @{ Id = 'P-013'; Metric = 'ServerCpuPercentMax';      Op = 'Max';   Limit = 70;    Source = 'proposed' }
    @{ Id = 'P-014'; Metric = 'FailoverResumeSeconds';    Op = 'Max';   Limit = 60;    Source = 'Large-scale checklist 04: delivery resumes within 1 minute after a node or backplane kill' }
)

function Get-PerfProfile([Parameter(Mandatory)][string]$Scenario) {
    if (-not $script:Profiles.Contains($Scenario)) { throw "Scenario '$Scenario' is not one of $($script:Profiles.Keys -join ', ')." }
    $p = $script:Profiles[$Scenario]
    $rounds = [int][math]::Ceiling($p.DurationMinutes * 60 / $p.IntervalSeconds)
    [pscustomobject]@{ Scenario = $Scenario; Atms = $p.Atms; Processes = $p.Processes; AtmsPerProcess = [int][math]::Ceiling($p.Atms / $p.Processes); Parallelism = $p.Parallelism
        IntervalSeconds = $p.IntervalSeconds; Rounds = $rounds; DurationMinutes = $p.DurationMinutes; StaggerSeconds = $p.StaggerSeconds
        ChaosFaultsPerAtmPerHour = $p.ChaosFaultsPerAtmPerHour; Purpose = $p.Purpose }
}

function Get-PerfThresholds { $script:Thresholds | ForEach-Object { [pscustomobject]$_ } }

# Capacity model: a worst-case estimate from the load shape, to size hardware BEFORE a run and to compare with measurements AFTER it.
# Worst case for ingest requests: every event travels in its own request (real Agents batch up to Transport:BatchSize, 200 by default).
function Get-CapacityModel {
    param([Parameter(Mandatory)][int]$Atms, [int]$HeartbeatSeconds = 30, [double]$EventsPerAtmPerHour = 1.0, [int]$DevicesPerAtm = 6, [int]$Operators = 0, [int]$OperatorsPerNode = 1000)
    if ($Atms -lt 1 -or $HeartbeatSeconds -lt 1) { throw 'Atms and HeartbeatSeconds must be at least 1.' }
    $hb = $Atms / $HeartbeatSeconds; $ev = $Atms * $EventsPerAtmPerHour / 3600
    [pscustomobject]@{
        Atms = $Atms
        HeartbeatsPerSecond = [math]::Round($hb, 2)
        EventsPerSecond = [math]::Round($ev, 3)
        IngestRequestsPerSecondWorstCase = [math]::Round($hb + $ev, 2)
        EventRowsPerDay = [int64][math]::Round($ev * 86400)
        DeviceRowsInProjectionCycle = $Atms * $DevicesPerAtm
        UserNodesForOperators = if ($Operators -gt 0) { [int][math]::Ceiling($Operators / $OperatorsPerNode) } else { 0 }
    }
}

# Compares measured values with the thresholds. $Measured is a hashtable of metric name to number; a threshold whose metric was not measured is NOT RUN, which fails the run:
# an unmeasured criterion is not a passed one.
function Test-PerfResult {
    param([Parameter(Mandatory)][hashtable]$Measured, [string[]]$NotApplicable = @())
    foreach ($t in Get-PerfThresholds) {
        if ($t.Metric -in $NotApplicable) { [pscustomobject]@{ Id = $t.Id; Metric = $t.Metric; Status = 'N/A'; Value = $null; Limit = $t.Limit; Source = $t.Source }; continue }
        if (-not $Measured.ContainsKey($t.Metric)) { [pscustomobject]@{ Id = $t.Id; Metric = $t.Metric; Status = 'NOT RUN'; Value = $null; Limit = $t.Limit; Source = $t.Source }; continue }
        $v = [double]$Measured[$t.Metric]
        $ok = switch ($t.Op) { 'Max' { $v -le $t.Limit } 'Min' { $v -ge $t.Limit } 'Equal' { $v -eq $t.Limit } }
        [pscustomobject]@{ Id = $t.Id; Metric = $t.Metric; Status = $(if ($ok) { 'PASS' } else { 'FAIL' }); Value = $v; Limit = $t.Limit; Source = $t.Source }
    }
}

# Turns the simulator's /sim/status snapshots (one per process) into the metrics above. Latency percentiles are NOT averaged: the worst process decides.
function Merge-SimulatorMetrics([Parameter(Mandatory)][object[]]$Snapshots) {
    $sum = { param($n) [double](($Snapshots | ForEach-Object { $_.$n } | Measure-Object -Sum).Sum) }
    $max = { param($n) [double](($Snapshots | ForEach-Object { $_.$n } | Measure-Object -Maximum).Maximum) }
    @{
        EventsSent = & $sum 'EventsSent'; EventsAccepted = & $sum 'EventsAccepted'; Duplicates = & $sum 'Duplicates'; Quarantined = & $sum 'Quarantined'
        EventBatchFailures = & $sum 'EventBatchFailures'; HeartbeatFailures = & $sum 'HeartbeatFailures'
        AcceptedMinusSent = (& $sum 'EventsAccepted') - (& $sum 'EventsSent')
        IngestP95Ms = & $max 'P95Ms'; IngestP99Ms = & $max 'P99Ms'
    }
}
