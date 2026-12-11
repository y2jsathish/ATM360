#Requires -Version 7
<#
.SYNOPSIS
    Runs one performance scenario (1, 10, 100, 1000 or 10000 simulated ATMs) against a LAB ATM360 server and judges it against the pass criteria.

.DESCRIPTION
    Two phases, so nothing writes to a database by surprise:
      -Phase Prepare : asks each simulator process for its fleet and saves provision-<n>.sql. A DBA applies those files to the LAB database (never production).
      -Phase Run     : starts the runs (staggered for 10,000), waits for them to finish, merges the simulator metrics, adds the metrics you measured elsewhere
                       (-ExtraMetricsPath, a JSON object of metric name to number: API latency, projection cycle, CPU, SignalR delivery, failover), evaluates every
                       criterion in _PerfCommon.ps1 and writes report.json and report.md. A criterion with no measured value is NOT RUN and fails the run.
    The simulator processes must already be started with Simulator:Target pointing at the lab server (see PHASE-15C-XFS-SIMULATOR.md, section 7).
    -DryRun prints the plan and sends nothing. NOT RUN end to end by the environment that wrote it (no PowerShell, no server, no SQL Server there).

.EXAMPLE
    .\Invoke-PerfScenario.ps1 -Scenario 1000 -SimulatorUrls http://sim1:5099 -Phase Prepare -OutputDirectory out\perf
.EXAMPLE
    .\Invoke-PerfScenario.ps1 -Scenario 10000 -SimulatorUrls (1..10 | % { "http://sim$_:5099" }) -Phase Run -ExtraMetricsPath out\perf\measured.json -NotApplicable FailoverResumeSeconds
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('1', '10', '100', '1000', '10000')][string]$Scenario,
    [Parameter(Mandatory)][string[]]$SimulatorUrls,
    [Parameter(Mandatory)][ValidateSet('Prepare', 'Run')][string]$Phase,
    [string]$OutputDirectory = (Join-Path (Get-Location) 'out\perf'),
    [string]$ExtraMetricsPath,
    [string[]]$NotApplicable = @(),
    [int]$PollSeconds = 15,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_PerfCommon.ps1')
$p = Get-PerfProfile $Scenario
if ($SimulatorUrls.Count -ne $p.Processes) { throw "Scenario $Scenario needs $($p.Processes) simulator process(es) of $($p.AtmsPerProcess) ATMs; $($SimulatorUrls.Count) URL(s) were given." }
$out = Join-Path $OutputDirectory "scenario-$Scenario"
function Say([string]$t) { Write-Host "[perf $Scenario] $(if ($DryRun) { '[dry run] ' })$t" }
function Prefix([int]$i) { "P$Scenario-$i-" }

if ($Phase -eq 'Prepare') {
    Say "provision $($p.Atms) ATMs over $($p.Processes) process(es): $($p.AtmsPerProcess) each"
    for ($i = 0; $i -lt $p.Processes; $i++) {
        $url = $SimulatorUrls[$i].TrimEnd('/')
        Say "POST $url/sim/fleet count=$($p.AtmsPerProcess) seed=$($i + 1) prefix=$(Prefix $i); GET $url/sim/provision.sql -> $out\provision-$i.sql"
        if (-not $DryRun) {
            New-Item -ItemType Directory -Force -Path $out | Out-Null
            Invoke-RestMethod -Method Post -Uri "$url/sim/fleet" -ContentType 'application/json' -Body (@{ count = $p.AtmsPerProcess; seed = $i + 1; prefix = (Prefix $i) } | ConvertTo-Json) | Out-Null
            Invoke-WebRequest -Uri "$url/sim/provision.sql" -OutFile (Join-Path $out "provision-$i.sql")
        }
    }
    Say 'Next: a DBA applies the provision-*.sql files to the LAB database, issues the per-terminal certificates, then run -Phase Run.'
    return
}

Say "run: $($p.Atms) ATMs, $($p.Rounds) rounds every $($p.IntervalSeconds) s (about $($p.DurationMinutes) min), parallelism $($p.Parallelism), chaos $($p.ChaosFaultsPerAtmPerHour) faults/ATM/hour, stagger $($p.StaggerSeconds) s"
for ($i = 0; $i -lt $p.Processes; $i++) {
    Say "POST $($SimulatorUrls[$i].TrimEnd('/'))/sim/run rounds=$($p.Rounds) intervalSeconds=$($p.IntervalSeconds) parallelism=$($p.Parallelism) chaosFaultsPerAtmPerHour=$($p.ChaosFaultsPerAtmPerHour)"
}
Say "poll /sim/status every $PollSeconds s until every process reports running=false; merge metrics; add $(if ($ExtraMetricsPath) { $ExtraMetricsPath } else { '(no extra metrics file)' }); evaluate; write report.json and report.md to $out"
if ($DryRun) { return }

New-Item -ItemType Directory -Force -Path $out | Out-Null
$started = Get-Date
for ($i = 0; $i -lt $p.Processes; $i++) {
    $url = $SimulatorUrls[$i].TrimEnd('/')
    Invoke-RestMethod -Method Post -Uri "$url/sim/run" -ContentType 'application/json' -Body (@{ rounds = $p.Rounds; intervalSeconds = $p.IntervalSeconds; parallelism = $p.Parallelism; chaosFaultsPerAtmPerHour = $p.ChaosFaultsPerAtmPerHour } | ConvertTo-Json) | Out-Null
    if ($i -lt $p.Processes - 1 -and $p.StaggerSeconds -gt 0) { Start-Sleep -Seconds $p.StaggerSeconds }
}
$deadline = $started.AddMinutes($p.DurationMinutes * 1.5 + 10)
do {
    Start-Sleep -Seconds $PollSeconds
    $status = foreach ($u in $SimulatorUrls) { Invoke-RestMethod -Uri ($u.TrimEnd('/') + '/sim/status') }
    $running = @($status | Where-Object { $_.running }).Count
    Say "$running of $($p.Processes) process(es) still running"
} while ($running -gt 0 -and (Get-Date) -lt $deadline)
if ($running -gt 0) { foreach ($u in $SimulatorUrls) { Invoke-RestMethod -Method Post -Uri ($u.TrimEnd('/') + '/sim/stop') | Out-Null }; throw 'The run did not finish inside its time limit; the simulators were stopped. The result is invalid.' }

$measured = Merge-SimulatorMetrics @($status | ForEach-Object { $_.metrics })
if ($ExtraMetricsPath) { (Get-Content -LiteralPath $ExtraMetricsPath -Raw | ConvertFrom-Json -AsHashtable).GetEnumerator() | ForEach-Object { $measured[$_.Key] = $_.Value } }
$results = @(Test-PerfResult -Measured $measured -NotApplicable $NotApplicable)
$results | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $out 'report.json') -Encoding utf8
$lines = @("# Performance run: $Scenario ATMs", '', "Profile: $($p.Purpose). Started $($started.ToUniversalTime().ToString('u')).", '', '| Id | Metric | Status | Value | Limit | Source |', '|---|---|---|---|---|---|') +
    ($results | ForEach-Object { "| $($_.Id) | $($_.Metric) | $($_.Status) | $($_.Value) | $($_.Limit) | $($_.Source) |" })
Set-Content (Join-Path $out 'report.md') -Value $lines -Encoding utf8
$bad = @($results | Where-Object Status -in 'FAIL', 'NOT RUN')
Say "$($results.Count - $bad.Count) of $($results.Count) criteria passed or not applicable; $($bad.Count) failed or not run. Report: $out"
if ($bad.Count -gt 0) { exit 1 }
