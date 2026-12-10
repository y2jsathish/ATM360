# ATM360 – Phase 12: Health Scoring

| | |
|---|---|
| **Phase** | 12 |
| **Builds on** | Phase 2 (HealthScore, bands), 3 (`core.ATMHealth`, `core.ATMHealthHistory`), 6 (device health formula), 9 (heartbeat, ATM detail API), 11 (alerts) |
| **Deliverables** | This document; `db/12_HealthScoring.sql` (one column); `src/Health/ATM.Health.Core` (pure scorer); `src/Health/ATM.Health.Engine` (SQL reader and writer, leader-elected service, health check); wiring in `ATM360.Api` (`HealthScoring:Enabled`, off by default); `appsettings.json` sample for both Alerting and HealthScoring; 80 new tests |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK, real SQL Server 2022) | **Not** verified here |
|---|---|
| Scorer unit tests (58): every category, every penalty edge, weights and re-weighting, capability exclusion, silent ATM, ceilings, band edges and hysteresis, options validation, 500 random inputs always inside 0 to 100, same input gives same answer. | **Real fleet data.** All weights, penalties, thresholds and the unsupported-OS list are defaults I chose. They have not been calibrated against real ATM incidents; expect to tune them. |
| Service tests against the real database (20): first score and history, unknown for a never-reported ATM, silent ATM, alerts by state (open and acknowledged count; suppressed and resolved do not), rule base severity, ATMs without a dispenser or sensors unit, backlog, clock and OS, no rewrite until the refresh interval, history rules, restart without history spam, hysteresis through the database, paging over 25 ATMs, leader election with a SQL application lock, health check, options validation, and role isolation. All pass under the least-privilege `atm360_worker` login as well as the admin login. | **Cassette and device status as direct inputs.** Nothing in the platform writes `core.DeviceStatus` or `core.CashCassette` yet (the ingest API stores events and heartbeats), so cash and device scores come from the alerts that Phases 6, 7 and 11 already derive from those conditions. Reading the tables directly is straightforward once something fills them. |
| End-to-end test: the agent posts a cash-empty event to the ingest API, the Phase 11 engine raises the alert, the scoring service scores the ATM, an operator reads Degraded with Cash 75 through the REST API, then the device clears and the ATM returns to Healthy 100 with three history points. | **Multi-node failover and the Windows host.** Leadership is tested with two services on one machine. |
| Timing at fleet size (opt-in test, `ATM360_SCALE=1`): 10,000 ATMs, 500 with an alert. First cycle (10,000 inserts) 17 s; a steady cycle where nothing changed 6 s, writing no rows. Measured in a container beside SQL Server on a shared build machine, with the test's own ATM list added to the query. | **Production-grade sizing.** The timing above is not a benchmark; real hardware, network latency, 10,000 ATMs with real alert churn and other load on the same server were not measured. |
| Whole solution builds without warnings; OpenAPI snapshot unchanged; all 1031 tests pass. | **Dashboard use of the new data.** The API already returns the six scores and the state; the reasons list is stored but not yet exposed (see caveats), and no trend chart exists (Phase 10 left it for later). |

One existing agent host test (`The_whole_agent_starts_records_its_lifecycle_and_stops_cleanly`) is an occasional timing flake that predates this phase; it did not fail in the final runs.

## 1. Architecture decisions

| Decision | Why |
|---|---|
| **A pure scorer plus a thin SQL service**, the same shape as Phase 11. | Every judgement is a function of one input record, tested without a database. The service only loads facts and writes results. |
| **Six categories exactly as `core.ATMHealth`**: Device, Cash, Network, Service, OS, Security. | The table, the API and the dashboard already carry them. No schema or contract change besides one nullable column. |
| **A category with no evidence is left out (NULL), never 100 and never 0.** Cash is left out when the ATM has no dispenser or recycler, security when it has no sensors unit, OS when the OS is unknown, service when the agent reports no backlog or uptime, and every alert-derived category while the ATM is silent and has nothing active. The others are re-weighted. | Phase 2 rule: unknown is not healthy. An ATM we cannot hear must never read as perfect because it has no alerts. |
| **Alert-derived categories**: 100 minus a penalty for each distinct alert type (Info 0, Warning 5, Minor 10, Major 25, Critical 40), using the rule's own base severity when the rule has one. | Same numbers as the Phase 6 device formula. Using the base severity means a critical site does not score lower for the same fault; the site's importance belongs to alert routing, not to the health of the machine. |
| **Network** from the heartbeat: under 60 s old 100, 60 to 120 s 60, 120 s or more 0 (silent); minus 10 or 30 for an agent clock 1 or 5 minutes out. | Phase 3's silent threshold is 120 s. A wrong clock breaks certificates and event ordering and is worth seeing early. |
| **Service** from the agent: events waiting in its outbox (20 or more −5, 200 −20, 1000 −40) and a restart in the last 5 minutes (−5). | A backlog means the link or the server is not keeping up, long before an ATM is declared silent. |
| **OS** from `core.ATM.OperatingSystem` against a configurable list of end-of-support systems (default: XP, Vista, 7, 8, Server 2003 and 2008, POSReady 2009, Embedded Standard 7), score 40. | Unpatched Windows is the main attack surface of an ATM. The list is a bank policy decision and the default is only a starting point. |
| **Overall = weighted mean** (Device 30, Cash 20, Network 20, Security 15, Service 10, OS 5), **then ceilings**: silent at most 40; an active Major alert at most 79; an active Critical alert at most 49. | A mean hides one serious problem. A tamper alert with everything else fine would average to 91 and read Healthy. Ceilings make the rule explainable to an operator: a Major alert means at least Degraded, a Critical alert means Critical. |
| **Bands** are Phase 2's (80 and over Healthy, 50 to 79 Degraded, below 50 Critical) **with hysteresis**: getting worse is immediate, getting better must clear the band's lower edge by 5 points. | A score hovering at 80 would flip state every cycle and generate noise. |
| **Write only what matters**: a changed score is written at once; an unchanged one is confirmed every 5 minutes; a history row is written on a band change, a move of 5 points or more, or every 15 minutes. | 10,000 ATMs times one update per 30 s cycle is pointless churn. History stays at a size that the 13-month retention in Phase 3 can carry. |
| **Reasons** are stored with each score (`ReasonsJson`, at most 1000 characters, cut at whole sentences). | A score with no explanation is not actionable: "Heartbeat is late", "CashEmpty (severity 4) lowers Cash by 25", "A severity 4 alert is active, so the score cannot be above 79". |
| **Runs inside the API process, off by default, one leader** chosen by a SQL application lock on a dedicated non-pooled connection, as in Phase 11. It connects as `atm360_worker`. | No new deployment unit before Phase 15; failover without an external coordinator. A defect in scoring can write scores, but cannot delete alerts or touch the audit log. |
| **Polls every 30 seconds** rather than reacting to events. | Heartbeat age changes with time alone, with no event to react to. One pass handles every cause. |

### Data flow

```mermaid
flowchart LR
  subgraph Inputs[SQL Server inputs]
    HB[core.Heartbeat<br/>age, backlog, clock, uptime]
    AL[alr.Alerts<br/>open and acknowledged]
    RU[alr.AlertRules<br/>base severity]
    DV[core.ATMDevice<br/>cash and sensors units]
    AT[core.ATM<br/>operating system]
  end
  subgraph SVC[Health service in ATM360.Api, leader only]
    RD[HealthStore.ReadPage<br/>1000 ATMs at a time]
    SC[HealthScorer<br/>pure, no I/O]
    DC[Decide<br/>changed or due?]
    WR[HealthStore.Write<br/>one tx per page]
  end
  HB --> RD
  AL --> RD
  RU --> RD
  DV --> RD
  AT --> RD
  RD --> SC --> DC --> WR
  WR --> CUR[core.ATMHealth<br/>current score + reasons]
  WR --> HIS[core.ATMHealthHistory<br/>trend points]
  CUR --> API[REST API and dashboard<br/>Phase 9 and 10]
```

### How one score is made

```mermaid
flowchart TD
  S([ATM inputs]) --> H{Heartbeat?}
  H -- never --> N0[Network, Service left out]
  H -- yes --> A{Age}
  A -- under 60 s --> N1[Network 100]
  A -- 60 to 120 s --> N2[Network 60]
  A -- 120 s or more --> N3[Network 0, ATM is silent]
  N1 --> W
  N2 --> W
  N3 --> W
  N0 --> W
  W[Alert categories: 100 minus a penalty per distinct alert type<br/>Device, Cash, Security, and Network, Service, OS alerts] --> M[Weighted mean of categories that have data<br/>Device 30, Cash 20, Network 20, Security 15, Service 10, OS 5]
  M --> C{Ceilings}
  C -- silent --> C1[at most 40]
  C -- Critical alert --> C2[at most 49]
  C -- Major alert --> C3[at most 79]
  C --> B[Band with hysteresis<br/>80+ Healthy, 50 to 79 Degraded, below 50 Critical]
  C1 --> B
  C2 --> B
  C3 --> B
  B --> O([Overall, state, reasons])
```

### State bands and hysteresis

```mermaid
stateDiagram-v2
  [*] --> Unknown: no data yet
  Unknown --> Healthy: first score 80+
  Unknown --> Degraded: first score 50 to 79
  Unknown --> Critical: first score below 50
  Healthy --> Degraded: score under 80 (at once)
  Degraded --> Critical: score under 50 (at once)
  Critical --> Degraded: score 55 or more
  Degraded --> Healthy: score 85 or more
```

## 2. ATM considerations

- **Silent ATMs.** A heartbeat older than 120 s gives Network 0 and caps the ATM at 40 (Critical). Nothing else about it is trusted, because it is no longer reporting.
- **Mass silence.** If a data centre link fails, every ATM goes silent at once and the fleet turns Critical. That is correct for the scores, but Phase 11's mass-silence guard already keeps the alert queue quiet in that case; the fleet-level health check is not changed by this phase.
- **Maintenance windows.** An ATM in a maintenance window is still scored. Alerts suppressed for maintenance are left out of the score (suppressed alerts do not count), so an ATM opened for service does not read as faulty; an ATM that is simply switched off still goes silent.
- **No cash dispenser.** Cash-in-only and similar ATMs are not penalised for having no cassette data.
- **Vendors.** Scoring reads the vendor-neutral alerts and heartbeat, so DN, NCR, Hyosung, GRG and OKI are scored by the same rules. Vendor-specific thresholds are not in this phase.
- **Cellular sites.** Backlog and heartbeat lateness show a weak link as a falling Network and Service score before it becomes an outage.

## 3. Risks and known caveats

| Risk or caveat | Mitigation or status |
|---|---|
| The weights and penalties are untuned defaults. | All are configuration (`HealthScoring:Scoring`); `AlgorithmVersion` is written with every score and history row so a change of numbers is visible in trends. Calibrate against a month of real incidents. |
| For a rule with no base severity the alert's severity already includes the site-criticality uplift from Phase 11, so the same fault can score lower at a critical site. | The seeded rules that matter for security (Tamper, Fraud) set a base severity. Setting one on the rest removes the effect. |
| The reasons list is stored but not returned by the API, and the dashboard cannot show it yet. | Needs a contract change (`HealthDto.Reasons`), which moves the OpenAPI snapshot; proposed for Phase 13. |
| One scoring pass reads every active ATM. Measured 6 s steady and 17 s first pass for 10,000 ATMs on a build machine. | Comfortably under the 30 s interval there, but not proven on real hardware. If it becomes a problem, score only ATMs whose inputs changed since the last pass. |
| The scoring service and the dashboard push are not connected: the dashboard sees a new score on its next refresh, not instantly. | The 5 s fleet cache and the list refresh already bound that delay. A push is a Phase 13 item. |
| Hysteresis depends on the stored previous state, so manually editing `core.ATMHealth` changes what the next score does. | Documented; the table is owned by the service. |
| An ATM missing from `core.Heartbeat` and with no alerts is stored as Unknown, not Critical. | Deliberate (never assume). The silent-ATM sweep in Phase 11 raises an alert for it, which then drives the score. |
| Leader failover takes up to 15 s plus one interval. | Acceptable for a score that changes slowly; the stored scores simply age until the new leader runs. |

## 4. Provisioning

1. Run `db/12_HealthScoring.sql` after `db/07_Security.sql` (and after `db/11_Alerting.sql`, because the service reads `alr.Alerts` and `alr.AlertRules`). It adds one column and one check constraint and can be run again safely.
2. Use the same worker login as the alert engine in `ConnectionStrings:Worker` (role `atm360_worker`). Nothing new is granted.
3. Set `HealthScoring:Enabled=true`. Adjust `HealthScoring:Scoring` weights, penalties, the category of each alert type and the unsupported-OS list to bank policy.
4. Watch the `health-scoring` health check: it reports the leader, the ATMs scored and the counts by state.

## 5. Next

Phase 13, advanced operations (maintenance windows, rule and channel management, reasons in the API). I will not start it until you approve.
