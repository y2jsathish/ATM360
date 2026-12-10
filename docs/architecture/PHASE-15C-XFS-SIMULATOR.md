# Phase 15C: XFS simulator

Project: `src/Simulator/ATM360.XfsSimulator`. Tests: `tests/ATM360.XfsSimulator.Tests` (46) and `tests/ATM.Api.Tests/SimulatorIntegrationTests.cs` (6, against the real API and SQL Server).

## 1. Two decisions you should know about
1. **.NET 8 vs .NET 10.** The brief says .NET 8. The whole repository is `net10.0` with central package management and a shared `Directory.Build.props`; a net8.0 project would have to opt out of both and could not reference the net10 contracts and monitoring libraries. I built it as net10.0, consistent with the rest.
2. **WPF vs browser dashboard.** WPF only builds on Windows and I have no Windows build here, so I could not compile or run one. The simulator serves a single-page browser dashboard (`/`) from the same process instead, which also works on a lab server without a desktop. A WPF shell over the same REST API is still open if you want it.

## 2. What it is, and the limit of its fidelity
A simulated ATM here is **not** a fake XFS service provider. It does not exercise the native XFS layer, the vendor translators or the agent process. It stands in for **what an agent sends to the server**: heartbeats, cash reports and events in the agent's own vocabulary (`ConditionRaised`, `ConditionCleared`, `LinkChanged`, `DeviceStatusChanged`, `AtmStateChanged`, with the agent's attribute keys, severity scale and class ids). To keep it from drifting from the real agent:

- device conditions come from the agent's own `ConditionEvaluator` (a fault sets the device state and signals; the evaluator decides the conditions and severities);
- the ATM state comes from the agent's own `AtmStateAggregator`.

What it proves: the server, database, status projection, alerting and dashboard path behave correctly under a realistic fleet and fault load. What it cannot prove: that a vendor's service provider reports the codes ATM360 expects. That is the job of Phase 15B (real hardware).

```mermaid
flowchart LR
  subgraph SIM[ATM360.XfsSimulator]
    FG[Fleet generator<br/>seeded, vendor mix] --> ATM[SimAtm x N<br/>devices, cassettes, faults]
    SC[Scenario engine<br/>15 built-in] --> ATM
    CH[Chaos / REST fault injection] --> ATM
    ATM -->|conditions via agent ConditionEvaluator,<br/>state via agent AtmStateAggregator| EV[Agent-shaped events,<br/>heartbeats, cash reports]
    EV --> PUMP[Pump: batch, retry, buffer, replay flag]
    API[REST /sim + dashboard]:::ui --> ATM
  end
  PUMP -->|HTTPS + per-terminal cert| ING[ATM360 ingest API]
  ING --> DB[(SQL Server)]
  DB -. compare .-> VAL[Reconciliation: expected vs stored]
  ATM -. expected conditions and state .-> VAL
  classDef ui fill:#eef;

```

## 3. Components
| Piece | File | Notes |
|---|---|---|
| Devices | `Domain.cs`, `Fleet.cs` | Card reader, cash dispenser or recycler (cassettes, reject bin), printer, PIN pad, SIU, plus barcode reader, camera and stand-alone deposit that ATM360 does not monitor (reported as unmonitored, never sent) |
| Fault injection | `SimAtm.cs` | 15 faults: cash low, cash empty, cassette removed, paper low, paper out, printer jam, card jam, safe door, cabinet door, UPS power failure, power loss, high temperature, tamper, XFS manager unavailable, network failure |
| Cash simulator | `SimAtm.Dispense/Replenish` | Cassette counts drive the cash conditions, so a busy ATM runs itself low then empty. Cash reports use the production ingest contract |
| Event generator | `SimAtm.cs` | Deterministic ids and sequences, so a run is reproducible |
| Scenario engine | `Scenarios.cs` | 15 built-in scenarios, each with checkpoints (state and conditions at given minutes). Runs on a manual clock (instant) or live at a speed factor |
| Fleet generator | `Fleet.cs` | Seeded; vendor mix, regions, recycler share, unmonitored-device share. Provisioning SQL and a cleanup script |
| Ingest driver | `Transport.cs` | Batching, retry, buffering while the network or power is down, replay flag, latency percentiles, chaos mode |
| REST API | `Program.cs` | `/sim/status`, `/sim/fleet`, `/sim/atms`, `/sim/atms/{t}/faults`, `/sim/scenarios/{name}/run`, `/sim/run`, `/sim/stop`, `/sim/provision.sql` |
| Dashboard | `wwwroot/index.html` | Fleet counts, ATM list, per-ATM detail, inject and clear, run scenarios, live metrics. No external requests |

### Scenario to signal mapping
UPS or power failure is modelled as the SIU reporting a vendor warning (ATM360 has no dedicated power signal) followed by a power loss (the ATM goes silent). High temperature is the SIU heat sensor, also a vendor warning. These are the closest existing signals, and a dedicated power/temperature signal would be a product change.

```mermaid
sequenceDiagram
  participant S as Scenario engine
  participant A as SimAtm
  participant P as Pump
  participant I as Ingest API
  participant D as SQL Server
  S->>A: Inject(NetworkFailure)
  S->>A: Inject(CashLow)
  A->>A: ConditionRaised + AtmStateChanged buffered
  P->>A: TakeBatch (network down: nothing)
  S->>A: Clear(NetworkFailure) after 10 min
  P->>A: TakeBatch (age over 30 s: IsReplay = true)
  P->>I: POST /ingest/events
  I->>D: store, de-duplicate on EventId, project status
  I-->>P: accepted n, duplicates 0
  P->>A: Acknowledge(n)

```

## 4. Test harness
- **Unit (46):** fleet determinism, vendor mix, device sets, every fault raises the evaluator's condition and clearing restores service, two faults sharing one condition do not clear each other, event vocabulary conformance, replay marking, cash behaviour, every built-in scenario passes its checkpoints, runner retry, chaos reproducibility, exact latency percentiles, REST API round trips.
- **Integration (6, real API plus SQL Server):** scenarios on 20 ATMs, duplicate replay, 100-ATM lab with random faults, an ATM going dark and replaying, cash reports, and the 1,000-ATM stress run. Each reconciles **every device's stored conditions and every ATM's reported state** against what the simulator expects.
- The reconciliation caught a real mistake in my own test (events in the future are quarantined by the server), which shows up as a quarantined count.

## 5. Validation metrics
Events sent, accepted, duplicates, quarantined, failed batches, heartbeats and failures, request latency p50, p95, p99, max, throughput. The pass criteria for a lab run: zero failed batches, accepted equals sent, zero quarantined, and a clean reconciliation.

## 6. Results measured here
| Run | Result |
|---|---|
| 100-ATM lab, 20 rounds, random faults | all events accepted, zero failures, reconciliation clean |
| 1,000-ATM stress, 10 rounds, random faults | 5,693 events and 11,000 heartbeats, zero failures, reconciliation clean, 281.9 s |

Latency was p50 39 ms, p95 5.7 s, p99 8.4 s, max 15.9 s. **Do not read those as production capacity.** The API ran in-process in a test host, 32 parallel clients, SQL Server in a container on the same machine, and the test host was logging every SQL statement to the console. They show that nothing is lost under that load, not how fast a production server is. Use the stress procedure below on your own hardware.

## 7. Running it
```
# lab: start the simulator (dry run: nothing is sent unless Simulator:Target is set)
dotnet run --project src/Simulator/ATM360.XfsSimulator -- --urls http://localhost:5099
# open http://localhost:5099

# register a fleet in a LAB database (never production), then point the simulator at the API
dotnet run --project src/Simulator/ATM360.XfsSimulator -- provision-sql 100 1 > provision.sql
sqlcmd -S <lab-server> -d ATM360 -I -i provision.sql
export Simulator__Target=https://atm360-lab.example.com/
export Simulator__CertificateDirectory=/lab/certs        # <terminal>.pfx per terminal, issued by the lab CA
export Simulator__CertificatePassword=...                # environment variable only
```
The per-terminal certificate path is the only part not exercised here (the tests inject the terminal identity instead of presenting a certificate), so treat it as unverified until the first lab run.

**100-ATM lab:** generate 100, run 60 rounds at 5 s with 6 faults per ATM-hour, then run each scenario once from the dashboard. **1,000-ATM stress:** generate 1,000, 32 parallel, 12 faults per ATM-hour; watch API CPU, SQL waits and the ingest p95. Pass: zero failed batches, accepted equals sent, p95 within your service level.

## 8. Deployment and rollback
A lab tool. It is not installed on ATMs or production servers. Provisioning writes only to ATM, device and nothing else; `Provisioning.Cleanup("<prefix>")` removes a simulated fleet again and refuses prefixes shorter than three characters. Rollback is deleting the simulated ATMs and stopping the process.

## 9. Not done
- A WPF dashboard (see section 1).
- Host telemetry (CPU, disk, services) and the XFS-manager host snapshot are not simulated; the XFS manager outage is simulated through device link loss.
- Native XFS fidelity (section 2).
