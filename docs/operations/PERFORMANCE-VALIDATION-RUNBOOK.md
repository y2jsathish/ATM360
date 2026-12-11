# Performance validation runbook (Workstream 6)

Date: 2026-12-11. Package: `deploy/perf` (`Invoke-PerfScenario.ps1`, `_PerfCommon.ps1`, `tests/Test-Perf.ps1`). **No scenario has been run.** The environment that wrote this has no PowerShell, no server and no SQL Server; the offline tests check profiles, the capacity model, threshold evaluation and dry runs, and CI runs them for the first time with this change. Every number in "Evidence so far" comes from earlier phase documents and is not a production capacity figure.

## 1. What is being validated

The path an ATM's data takes: Agent (or the XFS simulator standing in for it) to ingest API, SQL Server, status projection, alerting, SignalR to dashboards, and the REST API read path. It validates the **server side** under N ATMs. It does not validate Agents on real ATMs or XFS (that is the vendor certification and pilot).

| Component | Stood in by | Tool |
|---|---|---|
| ATM Agent | XFS simulator, up to 1,000 ATMs per process, 6 devices each, heartbeat and poll every 30 s (the Agent's own default) | `src/Simulator/ATM360.XfsSimulator`, REST `/sim/*` |
| Ingest, SQL, projection, alerting | the real lab server and a lab SQL Server | `Verify-Atm360Server.ps1` before the run |
| SignalR | dashboards held open by synthetic clients | `tools/ATM360.LiveLoad` |
| REST API reads | a read probe (see gap G1) | not provided |

## 2. Evidence so far (earlier phases, not repeated here)

| Evidence | Source | Limit of the evidence |
|---|---|---|
| 1,000 simulated ATMs, 10 rounds: 5,693 events and 11,000 heartbeats, zero failures, reconciliation clean, 281.9 s; latency p95 5.7 s | `PHASE-15C-XFS-SIMULATOR.md` section 6 | In-process test host, SQL in a container on the same machine, SQL statements logged to the console; the document itself says not to read it as capacity |
| 10,000 ATMs, 6 devices each: first projection 12.7 s, steady cycle 0.9 s | `PHASE-9C-STATUS-PROJECTION-ENGINE.md` | One node, local SQL Server, no concurrent ingest load, run once |
| SignalR at 1,000 real connections, Redis delivery across two processes, Azure SignalR | `PHASE-15A-SIGNALR-SCALE-OUT.md` ("Not verified") | Not done |

## 3. Scenarios and load profiles

Profiles are code (`_PerfCommon.ps1`) so the runbook and the script cannot drift. The chaos fault rate is an **assumption** (how often an ATM raises a fault); replace it with the pilot's measured rate.

| Scenario | ATMs | Simulator processes | Parallelism | Interval | Rounds | Duration | Stagger | Faults per ATM per hour | Purpose |
|---|---|---|---|---|---|---|---|---|---|
| 1 | 1 | 1 | 1 | 30 s | 20 | 10 min | none | 1.0 | Smoke: one ATM through the real path |
| 10 | 10 | 1 | 4 | 30 s | 30 | 15 min | none | 1.0 | Pilot-sized |
| 100 | 100 | 1 | 16 | 30 s | 60 | 30 min | none | 1.0 | Lab fleet with full reconciliation |
| 1000 | 1,000 | 1 | 32 | 30 s | 120 | 60 min | none | 1.0 | The 15C stress run against a real server |
| 10000 | 10,000 | 10 (1,000 each) | 32 | 30 s | 240 | 120 min | 60 s between processes | 0.5 | Target fleet, two or more user nodes |

The stagger is the ramp: ten processes started a minute apart reach full load in ten minutes, which also models a fleet coming back after an outage more gently than a thundering herd. Run a separate "all at once" restart test once the staggered run passes.

## 4. Capacity model

Worst case: every event travels in its own request (real Agents batch up to 200). `Get-CapacityModel` gives these figures; use them to size hardware before a run and to compare with measurements after.

| ATMs | Heartbeats per second | Events per second | Ingest requests per second (worst case) | Event rows per day | Device rows per projection cycle |
|---|---|---|---|---|---|
| 1 | 0.03 | 0.0003 | 0.03 | 24 | 6 |
| 10 | 0.33 | 0.003 | 0.34 | 240 | 60 |
| 100 | 3.33 | 0.028 | 3.36 | 2,400 | 600 |
| 1,000 | 33.33 | 0.278 | 33.61 | 24,000 | 6,000 |
| 10,000 | 333.33 | 1.389 | 334.72 | 120,000 | 60,000 |

Assumptions: heartbeat 30 s, 6 devices per ATM, 1 fault event per ATM per hour (0.5 at 10,000). Real event volume is higher than faults alone because status changes and cash reports also create events; **measure events per ATM per day at the pilot and put the real figure in**. Operators: about 1,000 concurrent dashboards per user node (`PHASE-15A`); two nodes minimum for resilience.

## 5. Metrics, thresholds and success criteria

A run **passes only when every criterion below is PASS or marked N/A with a written reason.** A criterion nobody measured is NOT RUN and fails the run. "Proposed" means no earlier document fixed the value; agree it with the service owner before the first formal run.

| Id | Metric | Limit | Source | Measured by |
|---|---|---|---|---|
| P-001 | Failed event batches | 0 | Phase 15C | simulator `/sim/status` |
| P-002 | Failed heartbeats | 0 | Phase 15C | simulator |
| P-003 | Quarantined events | 0 | Phase 15C | simulator |
| P-004 | Accepted minus sent | 0 | Phase 15C | simulator |
| P-005 | Ingest latency p95 | 2,000 ms | checklist 04 | simulator (worst process) |
| P-006 | Ingest latency p99 | 5,000 ms | proposed | simulator (worst process) |
| P-007 | Reconciliation mismatches (devices and ATMs versus what the simulator expects) | 0 | Phase 15C | **gap G2** |
| P-008 | Projection steady cycle | 10 s | proposed (9C: 0.9 s at 10,000) | server log or status endpoint |
| P-009 | Projection first cycle | 60 s | proposed (9C: 12.7 s) | same |
| P-010 | API read p95 (fleet list, ATM detail) with the run in progress | 500 ms | proposed | **gap G1** |
| P-011 | SignalR delivery p95 | 2,000 ms | checklist 04 | `ATM360.LiveLoad` (prints it; copy it into the measured file) |
| P-012 | SQL CPU, maximum | 70 % | proposed | PerfMon or SQL monitoring |
| P-013 | Server CPU, maximum | 70 % | proposed | PerfMon |
| P-014 | Resume time after killing a user node and the backplane | 60 s | checklist 04 | manual drill, multi-node runs only |

Also record, without a pass limit: memory and working set of the API and the Agent-equivalent processes, SQL log growth, tempdb, disk queue, and ingest throughput (events per second from the simulator).

## 6. Procedure

1. **Before.** Lab server only, never production. `Verify-Atm360Server.ps1` passes, a database backup exists, NTP is synchronised on every machine (delivery latency depends on it), two user nodes and Redis for scenario 10000 (`deploy/live`).
2. **Start the simulators** (one per 1,000 ATMs) with `Simulator__Target` pointing at the lab server and certificate settings from `PHASE-15C-XFS-SIMULATOR.md` section 7. The per-terminal certificate path has never been exercised: expect the first run to fail there.
3. **Prepare:** `Invoke-PerfScenario.ps1 -Scenario <n> -SimulatorUrls <urls> -Phase Prepare`. A DBA applies the `provision-*.sql` files to the lab database and issues the per-terminal certificates. The script never touches a database.
4. **Start the measurements** you own: PerfMon on server and SQL, `ATM360.LiveLoad` with 1,000 connections per user node (`--hold` at least the run length), the API read probe.
5. **Run:** `Invoke-PerfScenario.ps1 -Scenario <n> -SimulatorUrls <urls> -Phase Run -ExtraMetricsPath measured.json -NotApplicable <ids with reasons>`. It starts the runs, waits, merges the simulator metrics (counts summed, latency from the worst process), adds your numbers, evaluates, writes `report.json` and `report.md`, and exits 1 on any FAIL or NOT RUN.
6. **During 10000:** at the half-way point run the node-kill and backplane-kill drills and note the resume time (P-014).
7. **After.** Archive the reports, the PerfMon files and the SQL run time statistics with the change record. Reset the lab database before the next scenario.
8. Run scenarios in order. Do not start the next until the previous one passes: a failure at 100 is cheaper to understand than the same failure at 10,000.

`measured.json` is a flat object of metric name to number, for example `{ "ReconciliationMismatches": 0, "ProjectionCycleSeconds": 2.1, "ApiReadP95Ms": 180, "SignalRDeliveryP95Ms": 640, "SqlCpuPercentMax": 48, "ServerCpuPercentMax": 55 }`.

## 7. If a run fails

| Symptom | First look |
|---|---|
| Failed batches or heartbeats | Server and API logs for the first error; certificate failures show as 401 from every terminal at once |
| Quarantined events | Clock skew between simulator and server (events in the future are quarantined) |
| Latency climbs over time | SQL waits, log growth, index maintenance; compare with the capacity model before changing anything |
| Delivery p95 high, ingest fine | SignalR backplane or the number of user nodes |
| Mismatches | Do not tune: a mismatch means data was lost or wrong; stop and treat it as a defect |

## 8. Gaps (work needed before this is a complete package)

| # | Project | File | Class | Change | Reason | Effort (days) |
|---|---|---|---|---|---|---|
| G1 | tools | new `ATM360.ApiProbe` | `Program` | Read-path probe: authenticated GETs of fleet list and ATM detail at a fixed rate, prints p50, p95, p99 as JSON | P-010 has no tool | 1.5 |
| G2 | deploy/perf | new `Compare-SimulatorToServer.ps1` | n/a | Compare each simulated device's expected state with the server (the 15C test does it in-process; a real-server version does not exist) | P-007 has no tool | 2 |
| G3 | tools | `ATM360.LiveLoad/Program.cs` | `Program` | Option `--json` so the delivery summary can feed `measured.json` | Copying numbers by hand invites mistakes | 0.5 |
| G4 | ATM360.Api | status endpoint | n/a | Expose projection first and steady cycle time (read from the engine's own metric) | P-008 and P-009 are read from logs today | 1 |
| G5 | docs | this file | n/a | Replace proposed limits and the assumed fault rate with measured ones after the pilot | Honest numbers | 0.5 |

## 9. Not verified

Everything dynamic: no scenario was run, the per-terminal certificate path is untested, the PowerShell was not run on any machine (only CI will), the capacity model is arithmetic on assumptions, and no hardware sizing is claimed.
