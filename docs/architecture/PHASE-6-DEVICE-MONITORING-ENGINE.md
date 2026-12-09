# ATM360 – Phase 6: Device Monitoring Engine

| | |
|---|---|
| **Phase** | 6 of 15 – Device Monitoring Engine |
| **Builds on** | Phases 1 to 5 (approved and merged) |
| **Deliverables** | This document; library [`src/Monitoring/ATM.Monitoring.Core`](../../src/Monitoring/ATM.Monitoring.Core/); 121 unit tests in [`tests/ATM.Monitoring.Tests/`](../../tests/ATM.Monitoring.Tests/) |
| **Target** | .NET 10, warnings-as-errors, nullable enabled |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK) | **Not** verified here |
|---|---|
| Compiles with zero warnings. 121 new tests pass, and stayed green over nine consecutive runs; with Phases 4 and 5 the solution has 332 passing tests. | **No real device, service provider or Windows host.** Everything below the `IDeviceFactory` seam is the Phase 4 and 5 code, which has the same limits. |
| Pure logic, tested exhaustively: condition mapping for every device state and every `DeviceSignal` (a test fails if a new signal is added without a mapping), health formula, cache rules, ATM operational rules, back-off, recovery classification. | The numeric status codes behind the signals (Phase 5 section 9, still to be confirmed against your headers). Monitoring is only as right as those translations. |
| The running engine against scripted fake devices: polling, transient retry, escalation to a rebuilt session, immediate rebuild on a fatal error, unreachable and recovery, misconfiguration back-off, event-triggered early reads and their coalescing, forced rebuild on application disconnect, staleness, removal, hosted start and stop, DI. | Behaviour at production scale. These tests use real timers with millisecond intervals; they are stable but are timing-based, not a load test (Phase 15). |

## 1. Components

```
src/Monitoring/ATM.Monitoring.Core        -> Devices.Abstractions, Devices.Vendors, XFS.Contracts
  ConditionEvaluator        status -> conditions (pure)
  DeviceHealthCalculator    status + conditions -> 0..100 (pure)
  DeviceStateCache          current state of every device, change events, ordering and staleness rules
  AtmStateAggregator        devices of one ATM -> operational state (pure)  +  AtmStateTracker (keeps it current)
  DeviceSupervisor          one per device: poll loop, early refresh, recovery
  DeviceMonitoringService   hosted service: inventory, add/remove at run time, lifecycle
  StalenessWorker           hosted service: marks stale data, re-evaluates ATM state
  RecoveryClassifier, BackoffPolicy, MonitoringOptions, DI registration
```

```mermaid
flowchart TB
  subgraph Host["Phase 8 host (hosted services)"]
    SVC["DeviceMonitoringService"]
    STW["StalenessWorker"]
  end
  subgraph PerDevice["one supervisor per device"]
    SUP["DeviceSupervisor<br/>poll, early refresh, recovery"]
  end
  DF["IDeviceFactory (Phase 5)"]
  DEV["IATMDevice (Phase 5)<br/>status + notifications"]
  EV["ConditionEvaluator<br/>DeviceHealthCalculator"]
  CACHE["DeviceStateCache<br/>current state + change events"]
  ATM["AtmStateAggregator<br/>AtmStateTracker"]
  OUT["Phase 7 events, Phase 9 API,<br/>Phase 10 dashboard, Phase 11 alerts"]
  SVC -->|"one per inventory device"| SUP
  SUP --> DF --> DEV
  DEV -->|"GetStatusAsync"| SUP
  DEV -. "critical notification" .-> SUP
  SUP -->|"ApplyStatus / ApplyFailure"| CACHE
  CACHE --> EV
  STW -->|"Sweep"| CACHE
  CACHE -->|"changes"| ATM
  STW -->|"RecomputeAll"| ATM
  CACHE --> OUT
  ATM --> OUT
```

## 2. Architecture decisions

| # | Decision | Reason and consequence |
|---|---|---|
| **D1** | **Poll, and use events only to poll sooner.** A critical device notification triggers an immediate status read; the state always comes from a status read, never from the event payload. | One source of truth that is the same whether an event was missed, duplicated or reordered. A dropped event (Phase 4 can report one) costs at most one poll interval. Event correlation and replay are Phase 7. |
| **D2** | **One supervisor loop per device** owns the device, its sessions and its recovery. | Reads, rebuilds and shutdown for one device can never race, and a hung device cannot delay another. Matches the Phase 4 one-thread-per-session rule. |
| **D3** | **Evaluation is pure and the cache rebuilds everything derived on every change.** Conditions and health are never stored independently of the status, link and staleness they come from. | No mutator can leave a stale combination (for example "stale" with a health score). |
| **D4** | **Conditions, not alerts.** This phase says what is true; Phase 11 decides what to do. Severities are provisional. | Keeps alert policy (suppression, escalation, correlation) out of the engine. |
| **D5** | **Unreachable is distinct from Offline.** Offline is what the device reports; Unreachable is "we have no fresh status". | Treating a silent link as a healthy or offline device would be wrong in both directions. Phase 2 rule 3. |
| **D6** | **Stale data keeps its last known problems but loses "Online" and its score.** | A tamper seen before the link dropped must stay visible; a device we cannot hear from must not be shown as confirmed online. |
| **D7** | **Out Of Service is derived, in two places.** Per device: it cannot do its job (down, absent, or no denomination left). Per ATM: a critical device is out of service, or tamper is active. | Phase 2 section 5.3: Out Of Service is an operational conclusion, not a hardware state. |
| **D8** | **Failures are classified, not just retried.** Transient errors retry on the same session; repeated ones or fatal ones rebuild it; configuration errors are reported and retried slowly. | Hammering a misconfigured service wastes the XFS manager; leaving a hung session in place loses the device. |
| **D9** | **Polling cadence per class, with jitter.** SIU every 5 s, PIN every 60 s, everything else 30 s (all configurable). | Tamper and door changes are the most time-critical. Jitter stops many devices from reading in lock-step. |
| **D10** | **State lives in memory here.** Persistence into the Phase 3 tables is done by the ingestion path in Phases 7 and 8 from the change stream. | The cache is the read model for the engine and the API; the database is the record. Not adding a half-built writer now. |

## 3. How the brief's conditions are derived

| Condition | Derived from | Severity (provisional) |
|---|---|---|
| **Online** | Device state Online or Busy | Info |
| **Offline** | Device state Offline, PoweredOff or NoDevice | Major |
| **Mechanical Error** | Media jam, paper jam, cash unit or dispenser fault | Major |
| **Hardware Error** | Device state HardwareError, or a vendor extension rule reporting an error | Major |
| **Warning** | UserError state, unknown state, retain bin high or full, toner low or out, PIN encryptor not ready, vendor warning, unrecognised status code, cash list unreadable | Warning or Minor |
| **Out Of Service** (device) | Offline, PoweredOff, NoDevice or HardwareError; or a dispenser or recycler with no usable denomination | Major |
| **Out Of Service** (ATM) | See section 5 | n/a (operational state) |
| **Cash Low / Empty** | Cash unit signals from Phase 5 (device status and count thresholds, worse wins) | Minor / Major |
| **Paper Low / Out** | Printer paper aggregate from Phase 5 | Warning / Minor |
| **Tamper** | Tamper or internal tamper sensor active, or a door reported as tampered | Critical |
| **Door Open** | Cabinet or vandal shield door open | Minor |
| **Safe Open** | Safe door open (dispenser or cash-in module) | Major |
| **Fraud Suspected** (added) | Device reports a fraud attempt or potential fraud | Critical |
| **Unreachable** (added) | Link unreachable, or status stale | Major |

Findings are distinct per condition (the highest severity wins) and sorted worst first. A dispenser is only judged unable to dispense when its cash list was actually read and no denomination has a usable unit; missing cash data never raises Out Of Service, because absence of data is not a fault (it raises the "cash list unreadable" warning instead).

## 4. Device health calculator

```
score = max(0, 100 - sum of penalty(severity) over the distinct conditions)
score = min(score, ceiling(device state))
penalty:  Info 0, Warning 5, Minor 10, Major 25, Critical 40
ceiling:  HardwareError 30, Offline 20, PoweredOff 10, NoDevice 0, FraudAttempt 10, PotentialFraud 40, UserError 70
```

Online and Out Of Service are not penalised themselves: Online is the absence of a problem, and Out Of Service is a consequence of conditions already counted. Unknown state, no status yet, or stale data gives **no score** (Phase 2: excluded from scoring), shown as `HealthState.Unknown`. Bands are Phase 2's: 80 to 100 Healthy, 50 to 79 Degraded, 0 to 49 Critical. All weights are configuration. ATM-level health with the six categories is Phase 12 and will consume these device scores.

Worked examples (all covered by tests): clean device 100; paper low 95; cash low 90; paper jam 75; tamper 60; tamper plus jam plus empty cash plus safe open 0; hardware error with no other findings 30.

## 5. State cache and ATM operational state

**Cache rules** (Phase 2 section 6.1):

1. A status older than the stored one never overwrites it (counted, not silent).
2. Every change records what was raised and cleared; observers receive only real changes (state, condition set, health band, link, staleness), not every poll.
3. A status past its maximum age (3 poll intervals, minimum 15 s) is flagged stale by the sweeper.
4. One lock serialises mutation; observers run after it is released and a throwing observer cannot affect the cache or other observers.
5. Entries carry a version that increases on every replacement.

**ATM operational state** (`AtmStateAggregator`), in priority order:

```mermaid
flowchart TD
  A["Devices of one ATM"] --> B{"Any device<br/>reported yet?"}
  B -- "no" --> U["Unknown<br/>(awaiting first status)"]
  B -- "yes" --> M{"Inside a maintenance<br/>window?"}
  M -- "yes" --> MT["Maintenance<br/>(tamper still flagged)"]
  M -- "no" --> O{"Critical device out of service,<br/>or cannot dispense,<br/>or tamper active?"}
  O -- "yes" --> OOS["Out Of Service"]
  O -- "no" --> D{"Any other error, low or empty cash,<br/>door or safe open, warning,<br/>or device unreachable?"}
  D -- "yes" --> DG["Degraded"]
  D -- "no" --> W{"A critical device<br/>never reported?"}
  W -- "yes" --> U2["Unknown"]
  W -- "no" --> IS["In Service"]
```

* The critical device set defaults to dispenser, recycler and card reader. Phase 2 says the card reader is critical only when the ATM has no alternative service role; the engine does not model alternative roles, so remove `CardReader` from `CriticalDeviceClasses` for sites that have one.
* A stale or unreachable ATM keeps its last known state but is flagged `IsStale`, and an unreachable device always adds a Degraded reason, so a silent ATM is never shown as simply healthy (Phase 2 rule 3).
* `TamperActive` is true even inside a maintenance window: planned work does not excuse a tamper.
* Fraud suspicion is reported as a reason but does not by itself stop the ATM; that policy belongs to Phase 11.

## 6. Recovery logic

```mermaid
stateDiagram-v2
  [*] --> Connecting
  Connecting --> Connected: first good read
  Connecting --> Recovering: connect failed
  Connected --> Connected: read ok
  Connected --> Recovering: read failed
  Recovering --> Connected: read ok
  Recovering --> Recovering: retry same session, or rebuild with back-off
  Recovering --> Unreachable: N failed rebuilds in a row
  Unreachable --> Connected: a probe succeeds
  Unreachable --> Unreachable: keep probing at max back-off
  Connecting --> Misconfigured: configuration error
  Recovering --> Misconfigured: configuration error
  Misconfigured --> Connected: slow retry succeeds
  Misconfigured --> Misconfigured: retry every 5 min
```

| Failure | Action |
|---|---|
| Transient, device fault, protocol, or any non-XFS exception | Retry the same session after 5 s. After 3 in a row, rebuild. A failure while no device exists (connecting) counts as a failed rebuild. |
| Fatal, service hung, cancelled | Dispose the device (closing its XFS sessions) and rebuild at once. |
| Configuration, or a device class that is not monitored | Mark Misconfigured; retry only every 5 minutes. |
| Rebuild back-off | 2 s, 4 s, 8 s ... capped at 60 s, plus or minus 20 percent jitter. After 5 failed rebuilds the link is **Unreachable**; probing continues at the cap forever. |
| `ApplicationDisconnected` event | Force a rebuild on the next loop. |
| Any critical notification | Early status read, with a 500 ms debounce so the burst that accompanies a fault is one read. |

The loop never gives up and never busy-loops: every failure path waits. Stopping cancels the loop, disposes the device and waits up to the stop timeout, then abandons a supervisor that will not stop rather than blocking host shutdown.

```mermaid
sequenceDiagram
  participant S as DeviceSupervisor
  participant F as IDeviceFactory
  participant D as IATMDevice
  participant C as DeviceStateCache
  S->>F: CreateAsync(descriptor)
  F-->>S: device (sessions open)
  S->>D: subscribe Notifications
  loop every poll interval (jittered)
    S->>D: GetStatusAsync
    D-->>S: status
    S->>C: ApplyStatus (evaluate, score, diff, publish changes)
  end
  D-->>S: critical notification
  S->>S: debounce, read early
  D--xS: fatal error on read
  S->>C: ApplyFailure (Recovering)
  S->>D: DisposeAsync (closes sessions)
  S->>S: wait back-off
  S->>F: CreateAsync again
  Note over S,C: after N failed rebuilds the link is Unreachable, a later success returns to Connected and clears the condition
```

## 7. Background workers

| Worker | Type | Job |
|---|---|---|
| `DeviceMonitoringService` | hosted service | Reads the inventory at start, starts one supervisor per device, accepts `AddDeviceAsync` / `RemoveDeviceAsync` / `RequestRefresh` at run time, stops everything on shutdown. A bad inventory entry is logged and skipped, not fatal. |
| `DeviceSupervisor` (one per device) | internal loop | Polling, event-driven refresh, recovery. |
| `StalenessWorker` | hosted service | Every 5 s: mark stale statuses, recompute ATM states (this also notices a maintenance window opening or closing, which produces no device event). |

`AddAtm360Monitoring(configure)` registers all of it. It needs `AddAtm360DeviceAdapters` (and therefore `AddAtm360Xfs`). The inventory (`IDeviceInventory`) and maintenance windows (`IMaintenanceWindowProvider`) are replaceable; the defaults are the options list and "no windows".

## 8. DN, NCR, Hyosung, GRG, OKI

The engine is vendor-neutral by design: it consumes the Phase 5 common status and has no vendor branch. Anything vendor specific reaches it as a `DeviceSignal` produced by a Phase 5 vendor rule. What I cannot state, and have therefore made configurable rather than assumed, is whether any vendor's service provider needs a different polling interval (some providers are slow to answer status requests), or reports a transient condition that should not count as a failure. If lab testing shows that, `PollIntervals`, `FailuresBeforeRecovery` and the stale multiplier are the knobs, and a per-vendor override is a small addition.

## 9. ATM-specific considerations

* **Tamper first.** The SIU polls every 5 s, tamper is Critical, ignores maintenance windows for flagging purposes, and forces Out Of Service outside them.
* **Stop polling a broken device gently.** Back-off and the slow misconfiguration retry protect the XFS manager and the ATM's CPU.
* **No false health.** Unknown state, stale data and unreachable devices have no score and never read as Online.
* **Restart safety.** The cache starts empty and every supervisor reads immediately, so a service restart rebuilds the picture within one poll cycle; nothing depends on state surviving a restart.
* **Shutdown.** Disposing a device closes its XFS sessions through the Phase 4 close path, in the supervisor, before the XFS manager is torn down by the host.

## 10. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Wrong status code translation (Phase 5 section 9) | Wrong conditions | Lab checklist from Phase 5; unknown codes already surface as warnings. |
| Poll interval too slow for a fault | Delayed detection | Critical events trigger an immediate read; SIU is 5 s. |
| Event storm | Read amplification | Coalesced by the 500 ms debounce and the single pending refresh. |
| Hung device blocks shutdown | Slow stop | Stop timeout abandons the supervisor; Phase 4 watchdog bounds native calls. |
| Cache lost on crash | Brief blind period | Rebuilt within one poll cycle; persistence is a Phase 7 and 8 concern. |
| Critical set wrong for a site | Wrong Out Of Service | Configurable per deployment; card reader default is documented above. |
| Clock changes | Wrong staleness | Uses `TimeProvider` and UTC throughout; a large backwards jump would delay staleness, it cannot cause a false one. |

## 11. Deferred to later phases

Event correlation, deduplication, replay and the real-time bus (Phase 7); the Windows Service host, heartbeat and health checks (Phase 8); persistence to the Phase 3 tables and the API (Phases 8 and 9); the dashboard (Phase 10); alert rules, severity matrix and escalation (Phase 11); ATM-level six-category health (Phase 12); host metrics such as CPU and disk (Phase 13).

## 12. Approval requested

Approve Phase 6 so I can start **Phase 7 – Event Processing Engine**. As in earlier phases, the largest remaining risk is the unconfirmed XFS constants from Phase 5 section 9; confirming them (or sending sample captures) would let me turn the lab checklists into real fixtures.
