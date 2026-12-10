# Phase 9C: ATM status projection engine

Status: delivered for review. First of the four remediation phases.

## 1. Where this stands against Phase 16

Phase 16 (merged) already stopped ATMs staying "Unknown": it stores the agent's own operational conclusion at ingest, folds device events into `core.DeviceStatus`, and sweeps connectivity from heartbeat age in SQL. This phase does not redo that. It adds what was still missing for the brief:

| Brief | Before this phase | This phase |
|---|---|---|
| Dedicated project, interfaces `IStatusProjectionService`, `IDeviceStateCalculator`, `IATMStateCalculator`, `IHealthProjectionService` | Logic spread over SQL and the API project | New project `ATM360.StatusProjection`, pure calculators, tested without a database |
| Server-side aggregation across devices | Server trusted the agent's conclusion | Server derives the ATM state from device status, cash units, active alerts and the maintenance window. The agent's conclusion is the fallback when no device data exists. |
| Tiered rules (one critical device down is Degraded, two are Out Of Service) | Phase 2 rule: any critical device down is Out Of Service | Configurable policy, default tiered as the brief asks (see decision 3) |
| Heartbeat expiry (5 minutes is offline) | 120 s Silent, 900 s Disconnected | Configurable, defaults 120 s Silent and 5 minutes Disconnected |
| History of transitions | None | `core.ATMStatusHistory`, 90 days, served by a new endpoint |
| SignalR notifications | None | `AtmStatusChanged` pushed to ATM, region and fleet groups |
| 10,000 ATM throughput | Not measured | Measured, section 7 |

## 2. What was verified and what was not

| Item | State |
|---|---|
| 41 calculator tests (device and ATM state machines, thresholds, recovery, tamper, maintenance, stale data, options, startup refusal of two writers) | Verified, no database |
| 9 database tests (full cycle with history and publishing, heartbeat expiry, cash and alert inputs, page boundaries, batch procedure, ingest switch, history endpoint scope, purge) | Verified on SQL Server 2022, with the engine connected as the least-privilege worker login |
| 10,000 ATM run (6 devices each) | Verified once: first full projection 12.7 s, steady cycle 0.9 s (600 ATMs crossed a heartbeat threshold in it). Single-node, local SQL Server, no concurrent ingest load. |
| API contract | One additive endpoint, `GET /api/v1/atms/{terminalId}/status-history`; snapshot regenerated, diff is additive only |
| Script `db/16_StatusProjection.sql` | Applied twice to a populated database, re-runnable |
| `AtmStatusChanged` reaching a real dashboard over WebSockets | **Not verified.** The hub send and the client event exist; no WPF run is possible here. The dashboard's pages do not yet act on the event (section 9). |
| Behaviour with real agents and real hardware | **Not verified.** Inputs are the events and device states the earlier phases define; they were exercised with simulated devices only. |
| Multi-node leader failover | Same lock mechanism as the alert engine and health scoring, which were tested; not re-tested here. |

## 3. Architecture decisions

1. **The engine reads facts and the database applies changes.** The calculators are pure, so every rule has a unit test. The engine reads four small result sets per page of 1,000 ATMs and writes one stored procedure call per page, so 10,000 ATMs cost about 50 round trips a cycle.
2. **One writer.** Either this engine or the Phase 16 sweep owns `Connectivity`, `Operational`, `StatusReason` and `StatusSinceUtc`. Starting both is refused at startup, and while the engine owns status (`cfg Status.ProjectionEngine = 1`) the ingest path stores the agent's report but no longer refreshes status itself, so there is no flip-flopping between two writers. The engine warns at startup if that setting is not 1.
3. **Tiered critical-device rule, with a stated change from Phase 2.** The brief says a dispenser offline means Degraded and several critical devices offline means Out Of Service. Phase 2 rule 2 said any critical device down is Out Of Service. This phase follows the brief by default and keeps the Phase 2 behaviour as `Policy = AnyFailureIsOutOfService`. Which one is right is an operations decision: an ATM with a dead dispenser still serves balance and deposits at some banks and is truly out of service at others. Critical classes (card reader, dispenser, recycler) and the threshold (two) are configurable.
4. **The server's calculation wins when it has device data.** If the agent says Out Of Service and the server's rules say Degraded, the server's rules are shown. The agent's conclusion is used only when no device status exists. This is the price of having one rule set operators can change in configuration.
5. **Connectivity never changes the operational state.** A disconnected ATM keeps its last known state, flagged `[stale]` (Phase 2 rule 3). Operations sees both columns.
6. **Maintenance is an overlay and tamper beats it.** An open maintenance window shows Maintenance and ends without any event. Tamper or fraud on any device is always Out Of Service, window or not.
7. **Unknown is never turned into OK.** A device that never reported is Unknown. An ATM whose devices are all Unknown is Unknown, not In Service.
8. **`core.ATMStatus` is a view, not a table.** Phase 3 stores the status inline on `core.ATM` (one row per ATM, no second table to keep in sync). `core.vw_ATMStatus` gives the read model the brief names. Writing a second copy would add a consistency problem for no benefit.
9. **`core.ATMHealth` stays owned by the Phase 12 scoring service.** `IHealthProjectionService` reads the band for changed ATMs so a transition notification carries it; recomputing scores here would create a second scorer.
10. **Host telemetry reaches status through alerts.** The Phase 13 host alert rules turn telemetry into alerts, and a Major or Critical active alert degrades the ATM. Reading telemetry columns directly would duplicate those rules.

## 4. State machines

### Device

```mermaid
stateDiagram-v2
  [*] --> Unknown : no status row
  Unknown --> Ok : state Online or Busy
  Unknown --> Warning : condition raised, user error, alarm
  Unknown --> Failed : offline, powered off, no device, hardware error, fraud, OutOfService
  Ok --> Warning : condition raised, alarm raised, user error
  Warning --> Ok : conditions cleared and state Online
  Ok --> Failed : failure state or OutOfService
  Warning --> Failed : failure state or OutOfService
  Failed --> Ok : state Online and no conditions
  Failed --> Warning : state Online with conditions open
  note right of Failed : A status older than 30 minutes keeps its verdict and is flagged stale
```

### ATM operational state

```mermaid
stateDiagram-v2
  [*] --> Unknown : no device or agent report
  Unknown --> InService : a device reports Ok
  InService --> Degraded : warning, non-critical failure, major alert, one critical failure
  Degraded --> InService : all clear
  Degraded --> OutOfService : two critical failures (configurable)
  InService --> OutOfService : two critical failures
  OutOfService --> Degraded : one critical failure remains
  OutOfService --> InService : all clear
  InService --> Maintenance : window opens
  Degraded --> Maintenance : window opens
  Maintenance --> InService : window closes, all clear
  Maintenance --> Degraded : window closes, still degraded
  InService --> OutOfService : tamper or fraud
  Maintenance --> OutOfService : tamper or fraud
```

### Connectivity (heartbeat expiry)

| Heartbeat age | Connectivity |
|---|---|
| No heartbeat ever | Unknown |
| Up to 120 s (`SilentAfter`) | Connected |
| Over 120 s, up to 5 minutes (`DisconnectedAfter`) | Silent |
| Over 5 minutes | Disconnected (offline) |
| Heartbeat dated in the future (clock skew) | Connected |

### Transition rules, in the order they are applied

1. Tamper or fraud on any device: Out Of Service (always).
2. Maintenance window open: Maintenance.
3. No device has reported: the agent's reported state if there is one, otherwise Unknown.
4. Critical failures (device Failed, or a dispenser or recycler with no usable cash unit: Empty, Inoperative or Missing on every dispense or recycle cassette): tiered policy gives Degraded for one, Out Of Service from the threshold.
5. Any non-critical failure, any warning, or an active alert at or above `DegradedAlertSeverity` (default Major): Degraded.
6. At least one device Ok and nothing above: In Service. Otherwise Unknown.

Timeouts and recovery: there is no timer per device. Every cycle recomputes from stored facts, so a device that comes back, a cleared condition, a closed maintenance window or a resumed heartbeat is picked up on the next cycle (15 s by default) with no special recovery code. A transition is written once, with its previous values, so a flapping device shows up in the history rather than being hidden.

## 5. Data flow

```mermaid
sequenceDiagram
  participant Agent
  participant Ingest as Agent site
  participant SQL as SQL Server
  participant Eng as Projection engine (leader)
  participant Hub as Dashboard hub
  participant Ops as Dashboards
  Agent->>Ingest: events and heartbeat
  Ingest->>SQL: store events, usp_ApplyDeviceStatus, usp_ApplyAtmReportedState
  loop every 15 s
    Eng->>SQL: read a page of ATMs, devices, cash, alerts
    Eng->>Eng: calculate connectivity and operational state
    Eng->>SQL: usp_ApplyAtmStatusBatch (changes and history only)
    Eng->>SQL: read health band of changed ATMs
    Eng->>Hub: publish transitions
    Hub->>Ops: AtmStatusChanged to atm, region and fleet groups
  end
```

## 6. Database changes (`db/16_StatusProjection.sql`)

```mermaid
erDiagram
  ATM ||--o{ ATMDevice : has
  ATMDevice ||--o| DeviceStatus : latest
  ATMDevice ||--o{ CashCassette : holds
  ATM ||--o| Heartbeat : latest
  ATM ||--o| ATMHealth : scored
  ATM ||--o{ Alerts : raises
  ATM ||--o{ ATMStatusHistory : transitions
  ATM {
    tinyint Connectivity
    tinyint Operational
    nvarchar StatusReason
    datetime2 StatusSinceUtc
    tinyint ReportedOperational
  }
  ATMStatusHistory {
    bigint HistoryId
    datetime2 ChangedUtc
    tinyint PreviousConnectivity
    tinyint Connectivity
    tinyint PreviousOperational
    tinyint Operational
  }
```

* `core.ATMStatusHistory`, one row per transition (indexed by ATM and time, and by time for the purge).
* `core.vw_ATMStatus`, the read model.
* `core.usp_ApplyAtmStatusBatch(@Json)`, writes only rows that differ, moves `StatusSinceUtc` only on a real change, records transitions, refuses undefined state values.
* `core.usp_PurgeAtmStatusHistory`, called hourly by the leader with the configured retention (default 90 days).
* `cfg Status.ProjectionEngine` (default 0), and `usp_ApplyAtmReportedState` honours it.
* Grants: the worker role gets EXECUTE on the two new procedures; the API role gets SELECT on the history table. No table write permission is added.

## 7. Performance strategy (10,000 ATMs)

* Reads: four set-based queries per page of 1,000 ATMs, using the primary keys and the `AtmId` ranges. Active alerts are aggregated in SQL.
* Writes: one call per page; the procedure ignores unchanged rows, so a steady fleet writes almost nothing. History rows exist only for real transitions.
* Leader election: one node runs the cycle, others stand by (SQL application lock).
* Measured on a single local SQL Server 2022 container, 10,000 ATMs with 6 devices each, engine as the worker login:

| Cycle | Duration | ATMs written |
|---|---|---|
| First (everything changes from Unknown, 10,000 history rows) | 12.7 s | 10,000 |
| Steady state | 0.9 s | 600 (heartbeats crossing a threshold) |

* Not measured: concurrent ingest at 170 requests per second, a remote SQL Server, 50,000 ATMs. Extra headroom if needed: raise `PageSize`, lengthen `Interval`, and the cost scales with ATMs that changed, not with the fleet.
* The scale test is switched off by default (`ATM360_SCALE_TEST=1` runs it) so normal builds stay fast.

## 8. Deployment

1. Run `db/16_StatusProjection.sql` (after 15, re-runnable). No downtime.
2. On the user site set `"StatusDerivation": { "Enabled": false }` and `"StatusProjection": { "Enabled": true }`. `deploy/server/appsettings.UserSite.example.json` already has this. The engine needs `ConnectionStrings:Worker`.
3. Restart the user site. Starting with both enabled stops at startup with a clear message.
4. Set the writer switch: `UPDATE cfg.Configuration SET ConfigValue = N'1' WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine';`
5. Optional tuning in `StatusProjection`: `SilentAfter`, `DisconnectedAfter`, `Policy`, `OutOfServiceAtCriticalFailures`, `CriticalDeviceClasses`, `DegradedAlertSeverity`, `DeviceStaleAfter`, `HistoryRetention`. To match the Phase 2 rule exactly set `"Policy": "AnyFailureIsOutOfService"`.
6. Run `deploy/sql/Verify-Deployment.sql` and the production validation checklist below.
7. Health: `/health/ready` now includes `status-projection`.

## 9. Rollback

1. Set `"StatusProjection": { "Enabled": false }` and `"StatusDerivation": { "Enabled": true }`.
2. `UPDATE cfg.Configuration SET ConfigValue = N'0' ... 'Status.ProjectionEngine'` so ingest refreshes status again.
3. Restart the user site.
4. Nothing is dropped. The history table and view stay (harmless, additive), and ATM status columns keep their last values until the Phase 16 sweep rewrites them within one cycle.
5. To remove the engine entirely later: drop the history table, the view and the two procedures; remove the project reference. Not needed for rollback.

## 10. Production validation checklist

* [ ] `Verify-Deployment.sql` shows no FAIL; the "status writer setting" row matches what you enabled.
* [ ] `/health/ready` is healthy and the leader node logs "This node is the status projection leader".
* [ ] No warning about `Status.ProjectionEngine` in the leader's log.
* [ ] Within two cycles of go-live, no ATM with a fresh heartbeat shows Connectivity Unknown (Verify row "fresh heartbeat but Connectivity Unknown" passes).
* [ ] Pull one pilot ATM's network cable: Silent after 2 minutes, Disconnected after 5, back to Connected within a cycle of reconnecting; the operational state does not change and its reason shows `[stale]` while disconnected.
* [ ] Induce a non-critical fault (remove receipt paper): ATM Degraded within a cycle, reason names the printer, clears on recovery.
* [ ] Induce one critical device fault on a lab ATM: Degraded; two: Out Of Service (or per your policy).
* [ ] Open and close a maintenance window on a pilot ATM: Maintenance appears and ends without an event; opening the cabinet during the window still shows Out Of Service.
* [ ] `GET /api/v1/atms/{id}/status-history` lists the transitions above, newest first.
* [ ] A dashboard client receives `AtmStatusChanged` (check the client log; the UI does not render it yet).
* [ ] Steady-state cycle time (leader log or `/health/ready` data `lastCycleMs`) is well under the 15 s interval.
* [ ] Stop the leader node: another node takes over within about 15 s and status keeps updating.

## 11. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Tiered default differs from Phase 2 | Called out as decision 3; one setting restores the old rule; confirm with operations before go-live. |
| Server rules disagree with the agent's conclusion | Decision 4 makes the server authoritative when it has data; the agent's report is still stored and visible in `ReportedOperational`. |
| Device status is stale because events were lost | Stale statuses are flagged in the reason; Phase 7 journaling and replay keep loss rare. |
| Alert noise degrades ATMs | Only Major and above degrade, configurable. |
| Two writers if the config switch is forgotten | Startup refuses both services; the engine warns if the cfg switch is wrong; Verify shows the switch. |
| Status change bumps the ATM row version, which can fail a pending operator edit | Same as Phase 16: only on a real change; clients retry. |

## 12. Not done

* The dashboard pages do not yet re-render on `AtmStatusChanged`. The client raises the event; pages still refresh on their existing schedule and on resync. Wiring the view models is a small, WPF-only follow-up that cannot be built or run here.
* Host telemetry is used through alerts, not read directly (decision 10).
* No separate device-level history; device changes are in `evt.HardwareEvents`.

## 13. Files

* `src/Status/ATM360.StatusProjection/` (Model, Options, Calculators, Store, Service, ServiceCollectionExtensions)
* `tests/ATM360.StatusProjection.Tests/CalculatorTests.cs`, `tests/ATM.Api.Tests/StatusProjectionTests.cs`
* `db/16_StatusProjection.sql`, `db/README.md`
* API: `HubStatusSink.cs`, `Notifier.cs`, `ReadEndpoints.cs` (status-history), `Program.cs`, `appsettings.json`; contracts `Dtos.cs`; data `Entities.cs`, `Atm360DbContext.cs`
* Dashboard client: `LiveClient.cs` (`AtmStatusChanged` event)
* `deploy/server/*.example.json`, `deploy/sql/Verify-Deployment.sql`, `docs/api/openapi.v1.json`, `ATM360.sln`
