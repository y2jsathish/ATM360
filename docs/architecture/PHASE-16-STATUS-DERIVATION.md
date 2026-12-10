# Phase 16: ATM and device status derivation

Status: delivered for review. This closes the go-live blocker found in Phase 15: nothing wrote `core.ATM.Connectivity`, `Operational`, `StatusSinceUtc` or `core.DeviceStatus`, so the dashboard's status columns and the fleet summary stayed at "Unknown" for every ATM even though heartbeats, events, alerts, health and cash all worked.

## 1. What was verified and what was not

| Item | State | How |
|---|---|---|
| Script `db/15_StatusDerivation.sql` | Verified | Applied twice to a populated database (re-runnable) and once to a database built from scripts 00 to 14. `99_Validate` printed no FAIL. |
| Pure derivation rules | Verified | 9 unit tests: latest-state wins, time-ordered fold, older events never overwrite, no invented "OK", class specific flags only for the classes they describe. |
| Stored procedures (thresholds, maintenance overlay, tamper exception, ordering, bad input) | Verified | 11 tests against SQL Server 2022. |
| Events through the real API into status | Verified | End-to-end test posts agent events through the ingest endpoint, then checks ATM and device status, an out-of-order recovery, a late replay that must not bring a fault back, and the sweep moving connectivity. Passed as the admin login and again with the app connected as the least-privilege **ingest** login and the sweep as the **worker** login. |
| Status as the API serves it | Verified | Test reads the ATM detail and the fleet summary. |
| Whole test suite | Verified | See section 9. |
| Behaviour on real agents and real ATM fleets | **Not verified** | The agent's `AtmStateChanged` and condition events are produced by Phase 6 and 7 code that was tested with simulated devices only. |
| Scale of the sweep | **Not verified** | One set-based statement per cycle; designed for tens of thousands of ATMs, not load tested. |
| Push to the dashboard on status change | **Not built** | See section 8. |

## 2. Architecture decisions

```mermaid
flowchart LR
  subgraph Agent["ATM agent"]
    EV["Device events<br/>ConditionRaised / Cleared<br/>DeviceState"]
    AS["AtmStateChanged<br/>agent's operational conclusion"]
    HB["Heartbeat every 30 s"]
  end
  subgraph AgentSite["Agent site (atm360_ingest)"]
    ING["Ingest: store events"]
    PRJ["StatusProjector<br/>fold in time order"]
  end
  subgraph UserSite["User site worker (atm360_worker)"]
    SW["Status sweep every 15 s<br/>leader elected"]
  end
  DB[("SQL Server")]
  EV --> ING
  AS --> ING
  ING --> PRJ
  PRJ -->|"usp_ApplyDeviceStatus<br/>older never overwrites newer"| DS["core.DeviceStatus"]
  PRJ -->|"usp_ApplyAtmReportedState"| RP["core.ATM Reported*"]
  HB -->|"usp_UpsertHeartbeat"| H["core.Heartbeat"]
  SW -->|"usp_RefreshAtmStatus"| ST["core.ATM<br/>Connectivity, Operational,<br/>StatusReason, StatusSinceUtc"]
  H --> SW
  RP --> SW
  ST --> API["API and dashboard"]
  DS --> API
  DS --- DB
  ST --- DB
```

1. **Two facts, two mechanisms.** Operational state and device state change when something happens, so they are written when the event arrives. Connectivity changes when something stops happening, and silence produces no event, so it is swept on a timer. This follows Phase 2 rule 3: connectivity is orthogonal to the operational state.
2. **The agent's conclusion is the source for the ATM's operational state.** The agent already derives it from all devices with the site's critical-device rules (Phase 6) and ships it as `AtmStateChanged`. The server stores it rather than re-deriving it from partial data, so there is one rule set, not two that can disagree.
3. **Latest state only, with ordering.** `core.DeviceStatus` and the `Reported*` columns hold the latest value. An observation not newer than the stored one is ignored (Phase 2 rule 1), so replaying an outage's backlog cannot undo newer information. No lookback query over the partitioned event table is needed, which also avoids losing state for a stable ATM whose last change is older than event retention.
4. **Planned maintenance is an overlay, not a state the agent must know.** The displayed `Operational` is `Maintenance` while the ATM's window is open, and returns to the reported state when it ends, with no event needed. A reported active tamper (reason starts with `TamperActive`) is never hidden by a window (Phase 2 rule 2).
5. **Best effort on the ingest path.** The status write happens after the events are stored. If it fails, the failure is logged and ingest still succeeds. The next batch repairs it, because only the latest state is kept.
6. **Least privilege unchanged.** All three procedures are owned by `dbo`. The ingest login gets EXECUTE on the two it needs, the worker login on the sweep. No new table permissions.
7. **The sweep is leader elected** with a SQL application lock, like the alert engine and health scoring, and runs in the user-site process using `ConnectionStrings:Worker`. It is off by default (`StatusDerivation:Enabled`).

## 3. Rules

### Connectivity

```mermaid
stateDiagram-v2
  [*] --> Unknown : no heartbeat yet
  Unknown --> Connected : first heartbeat
  Connected --> Silent : no heartbeat for 120 s
  Silent --> Disconnected : no heartbeat for 900 s
  Silent --> Connected : heartbeat
  Disconnected --> Connected : heartbeat
```

Thresholds are `Heartbeat.SilentThresholdSeconds` (existing, 120) and the new `Heartbeat.DisconnectedThresholdSeconds` (900) in `cfg.Configuration`. If the second is not larger than the first, the sweep uses the first plus one second.

### Operational state

| Situation | Displayed `Operational` |
|---|---|
| Agent has not reported yet | Unknown |
| Agent reported InService, Degraded, OutOfService or Maintenance | That state, with its reason in `StatusReason` (a stale conclusion gets `[stale]` appended) |
| Planned maintenance window is open | Maintenance, reason "Maintenance window", unless the reported reason is an active tamper |
| ATM is Silent or Disconnected | Unchanged. It keeps its last known state. Operations sees the connectivity column next to it. |

`StatusSinceUtc` moves only when `Connectivity` or the displayed `Operational` changes.

### Device status

* **State**: the device state carried by the latest relevant event.
* **Conditions**: raised and cleared conditions are folded in time order and kept in `DetailJson` (`{"conditions":[...]}`). `Alarm` is Raised while any condition is open and Clear when none is. The `Online` pseudo-condition is ignored.
* **Class specific columns**: `TamperActive` and `AnyDoorOpen` for the SIU; `SafeOpen` for the SIU and dispensers or recyclers; `PaperState` for receipt printers (Out 3, Low 2, Ok 1 only when the printer is Online or Busy, otherwise Unknown 0). Every other combination stays NULL, meaning not applicable, never a default "OK". `TonerState` and `RawXfsStatusCode` are not derived.

## 4. ATM-specific considerations

* A reconnect storm replays hours of events at once. Ordering by event time makes the replay harmless.
* A device with no events yet has no `DeviceStatus` row, so the API shows no status for it. That is accurate, not a defect.
* The agent site must reach `core.DeviceStatus` and `core.ATM` only through the two procedures. The ingest login keeps its existing direct permissions from Phase 3; they are not widened.
* ATM clocks drift. The status time is the event's time, clamped to the receive time so the table's skew constraint holds.

## 5. Vendor differences

None in this phase. Vendor differences are absorbed earlier, in the adapters and profiles, which produce the same device states and conditions for every vendor. This phase consumes only those vendor-neutral outputs. The one vendor-visible effect is that a vendor whose adapter reports fewer conditions (for example a printer without paper-low support) shows paper state Unknown, not Ok.

## 6. Risks and mitigations

| Risk | Mitigation |
|---|---|
| The sweep is not running (disabled, no worker connection string, no leader) | `Verify-Deployment.sql` warns when ATMs have a fresh heartbeat but Connectivity is still Unknown. `/health/ready` includes a `status-derivation` check that fails when the leader stops finishing cycles. |
| Status stays Unknown for ATMs that send no `AtmStateChanged` | `Verify-Deployment.sql` lists connected ATMs without a reported state. Most likely cause: no monitored devices in the agent's configuration, or device names that do not match the server. |
| Dev sample data (`10_Sample_Data_DEV_ONLY.sql`) sets states by hand; the sweep recomputes them | Do not enable the sweep on a database with hand-set sample data, or expect the values to be recomputed. Production databases have no such data. |
| Two ingest nodes handle batches for one ATM at the same moment | Device updates are ordered by observed time in SQL; the condition set is folded from what was read, so a rare race can drop a condition until the next event for that device. The next raised or cleared condition for the device rewrites the set. |
| A status change bumps the ATM row version, which can fail an operator's pending edit with a precondition error | It happens only when the status actually changes. The client retries with the new version. |
| Status write failure on ingest | Logged as a warning, ingest unaffected, repaired by the next change (decision 5). |

## 7. Deployment

1. Run `db/15_StatusDerivation.sql` (after 14, re-runnable). It adds three columns to `core.ATM`, one configuration key, one function and three procedures.
2. On the user site set `"StatusDerivation": { "Enabled": true }`. The example `deploy/server/appsettings.UserSite.example.json` already does. The agent site keeps it off.
3. Run `deploy/sql/Verify-Deployment.sql`. The two new fleet checks should pass once heartbeats arrive and the first agent state reports come in.
4. The upgrade needs no downtime. Until the sweep is enabled, status stays as before.

## 8. Not done (deliberately)

* **Live push of status changes.** Today the dashboard sees a change on its next refresh. The alert and event feeds already push; adding a status push means choosing which transitions are worth a message, which is an operations decision.
* **Status history.** Only the latest state is stored. The agent's `AtmStateChanged` events remain in `evt.HardwareEvents`, so history can be read from there and a dedicated history table can come later.
* **Server-side re-derivation of operational state.** If you later want the server to derive it from device status rows (for example for agents that do not send `AtmStateChanged`), the data is now there.

## 9. Test results

New tests: 9 rule tests, 11 database tests, 1 end-to-end through the API, 1 options test, plus the configuration examples now assert the new setting. See the pull request for the full-suite totals.

## 10. Files

* `db/15_StatusDerivation.sql`
* `src/Server/ATM360.Api/Services/StatusProjection.cs`, `StatusSweep.cs`, `EventIngest.cs`, `Program.cs`, `appsettings.json`
* `deploy/sql/Verify-Deployment.sql`, `deploy/server/*.example.json`
* `tests/ATM.Api.Tests/StatusDerivationTests.cs`, `DeploymentConfigTests.cs`
* `db/README.md`, this note
