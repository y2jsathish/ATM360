# ATM360 – Phase 14: Predictive Analytics

| | |
|---|---|
| **Phase** | 14 |
| **Builds on** | Phase 3 (`core.CashCassette`, `core.CashLevelHistory`), 9/9b (API, transport), 11 (alerts), 12 (health), 13 (host monitoring) |
| **Deliverables** | This document; `db/14_Analytics.sql`; `src/Analytics/ATM.Analytics.Core` (pure analytics); cash level reporting in the agent (`CashLevelSource`, `CashLevelSender`); `AnalyticsEndpoints` in the API; tests |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10, real SQL Server 2022) | **Not** verified here |
|---|---|
| Whole solution builds without warnings; all test projects pass. | **Forecast accuracy on real ATMs.** The method is tested against synthetic withdrawals whose answer is known (steady, replenished, deposits, weekend peaks, varying days). Nobody has measured how close it is on a bank's real cash demand. Run it beside actual replenishment records for a few weeks before relying on the dates. |
| 29 pure analytics tests: cash forecast (steady, insufficient data, replenishment, deposit, not depleting, already low or empty, beyond horizon, weekday pattern, range), paper cycles, MTTR, MTBF, availability (overlap and clipping), recurrence, risk score, capacity. | **The agent reading real cash units.** `CashLevelSource` is tested with constructed device states. Whether each vendor's service provider reports cash unit counts, capacity and thresholds the same way (Phase 4 and 5 adapters) is unverified on real devices. |
| 6 agent tests: cash units reported with the device id the events use; unreadable, stale, unconfigured and non-cash devices are never reported; interval and delivery rules; the sender. | **Scale.** Fleet endpoints are computed on read and capped (1000 cassettes, 200,000 alerts). Timing at 10,000 ATMs was not measured. |
| 13 SQL and API tests: cash ingest (history thinning, replenishment, older report ignored, skipped and refused units, 403, 404, 400), per-ATM forecast, cash outlook, paper, reliability, recurring faults, risk, capacity, region scoping. One end-to-end test sends 73 hourly reports through the real sender and API and reads the forecast, which survives a refill. | **Paper level.** The devices report only OK, Low and Out. Paper is predicted from how long previous rolls lasted, not from a measurement. |
| OpenAPI snapshot regenerated, additive only. `db/14` applies twice cleanly. | **No dashboard screen** for forecasts yet. The API returns everything a screen needs. |

## 1. A gap found and closed first

Phase 3 created `core.CashCassette` and `core.CashLevelHistory`, but **nothing wrote to them**: the pipeline carried events, not cash levels. A forecast needs the levels. So this phase adds the missing path before any analytics: the agent reports the cash units of each dispenser or recycler (`POST /api/v1/ingest/cash`), and `core.usp_ReportCashLevels` keeps the current level and the history. Without it every forecast would say "insufficient data".

## 2. Architecture decisions

| Decision | Why |
|---|---|
| **Analytics are computed when asked, from existing rows, and nothing new is stored.** | Nothing to keep in step with the alerts and levels it comes from; every number can be traced to rows; no extra service to run or monitor. The price is query cost, handled by caps and by reading one point per hour. |
| **Plain methods an operator can check**: a withdrawal rate over the last 7 days, shaped by day of week, projected hour by hour. No machine learning. | A date nobody can explain does not get a cash van sent. With a few weeks of history per ATM a simple rate with a weekday pattern is as good as anything fancier, and every number has a stated basis. |
| **It says "insufficient data" instead of guessing**, and confidence is None, Low, Medium or High with a stated reason. | A wrong date is worse than no date. |
| **Replenishments are detected, not assumed**: a rise of at least 25% of capacity (and 50 notes) in one report, or the proc's own flag. The jump is never counted as a withdrawal; a smaller rise is a deposit and counts as zero. | Netting a refill against consumption gives a negative rate and nonsense forecasts. |
| **History is thinned at the source**: one point per cassette per 10 minutes at most, plus every replenishment, plus at least hourly. Reads take the last point of each hour. | A busy cassette would otherwise write thousands of rows a day. |
| **Availability is defined, not assumed**: downtime is the time under outage-type alerts (`AtmOffline`, `DeviceOutOfService`, `CashEmpty` by default), counted once when they overlap, clipped to the window; an open outage runs to now. | One stated definition that can be changed in configuration. |
| **A failure is an alert of severity 4 (Major) or higher.** MTTR counts resolved failures only; open ones are reported apart, never guessed. MTBF is uptime divided by failures and is absent when there were none. | Honest handling of the two numbers that are easiest to flatter. |
| **Failure risk is a rule-based score with its reasons**, not a model: failures in 7 days (15, 30, 45), rate at least twice (+15) or 1.5 times (+8) the previous 23 days, the same fault three times in 30 days (+20), a Critical in 7 days (+10), a failure still open (+10). | "Device failure prediction" from alerts alone cannot be a trained model without labelled failures. This flags the ATMs that are already misbehaving, with the reason on the screen. It is an indicator, not a probability. |
| **Paper is predicted from roll life**: next low = last low + the median gap of the last six. PaperLow and PaperOut overlapping count as one cycle. At least three events are needed. | The only evidence there is. |
| **Reads are scoped like every other read**: a caller sees only their regions and vendors; other ATMs return 404 or are left out of fleet figures. | Same rule as the rest of the API. |
| **Read-only, and the agent never reports unknown cash as a level.** A device whose cash units could not be read, or whose status is stale, is left out, so the server keeps the last known value instead of "empty". | The Phase 2 rule: unknown is not zero. |

### Data flow

```mermaid
flowchart LR
  subgraph AG[Agent on the ATM]
    DEV[Dispenser and recycler status<br/>cash units from XFS]
    SRC[CashLevelSource<br/>skips unreadable or stale units]
    SND[CashLevelSender<br/>state, not history: latest wins]
  end
  subgraph SV[ATM360 server]
    ING[POST /ingest/cash]
    PRC[core.usp_ReportCashLevels]
    CAS[(core.CashCassette<br/>current level)]
    HIS[(core.CashLevelHistory<br/>point per change, max 1 per 10 min)]
    ALR[(alr.Alerts<br/>Phase 11)]
    ANA[Analytics, computed on read<br/>ATM.Analytics.Core, no I/O]
    API[GET /atms/id/forecast<br/>GET /analytics/cash-outlook, reliability,<br/>recurring-faults, capacity]
  end
  DEV --> SRC --> SND --> ING --> PRC --> CAS
  PRC --> HIS
  HIS --> ANA
  ALR --> ANA
  CAS --> ANA
  ANA --> API
```

### How a cash forecast is made

```mermaid
flowchart TD
  A[Level samples, last 28 days<br/>one per hour plus every replenishment] --> B{Rise of 25% of capacity<br/>or flagged Replenished?}
  B -->|yes| C[Start a new cycle at this sample<br/>the jump is never counted as withdrawal]
  B -->|no| D[Interval: notes taken = drop between samples<br/>small rises are deposits, counted as zero]
  C --> D
  D --> E{At least 4 samples and 6 hours<br/>in the last 7 days?}
  E -->|no| F[InsufficientData<br/>no date is offered]
  E -->|yes| G[Rate = notes taken / hours observed]
  G --> H{14 days or more of history<br/>and every weekday seen 12 h?}
  H -->|yes| I[Shape the rate by day of week]
  H -->|no| J[Flat average rate]
  I --> K[Project hour by hour from the latest level]
  J --> K
  K --> L[Low and empty times<br/>range from how much whole days vary]
  K --> M[Not within 21 days:<br/>BeyondHorizon]
```

## 3. What each endpoint answers

| Endpoint | Answers |
|---|---|
| `GET /api/v1/atms/{terminalId}/forecast` | For each dispensing or recycling cassette: status, confidence, withdrawal rate, time to low and to empty, the range, the basis in words, capacity advice. Paper forecast. Failure risk with reasons. |
| `GET /api/v1/analytics/cash-outlook?hours=48&region=&limit=500` | Cassettes already low or empty, or forecast to reach low within the horizon, soonest first. Says how many cassettes were evaluated, how many had no forecast, and whether the list was cut. |
| `GET /api/v1/analytics/reliability?days=30&groupBy=none\|region\|vendor\|atm&region=` | Availability, MTBF, MTTR (mean, median, P90), failures, open failures, downtime. `atm` shows the 100 least available. |
| `GET /api/v1/analytics/recurring-faults?days=&min=&region=&limit=` | The same fault on the same device of the same ATM at least `min` times, with median gap, mean repair time and a trend (accelerating, steady, slowing). |
| `GET /api/v1/analytics/capacity?region=` | Demand per region and currency, and the cassettes too small for the target cover (default 7 days plus a 20% margin), with the advice. |

## 4. ATM considerations

- **Weekly pattern matters.** Cash demand peaks at weekends and around salary dates. The weekday pattern needs 14 days of history; a month-end or salary-date effect is **not** modelled, so forecasts around those dates will run late. The range (earliest and latest empty) widens when days vary a lot.
- **Cash that is topped up between samples** is handled by replenishment detection; a partial top-up smaller than 25% of capacity looks like a deposit and is not treated as a new cycle.
- **Denominations are separate cassettes.** Each is forecast alone; the capacity view sums demand by region and currency.
- **A cassette with no sample for days** projects from now with its last count, so its date may be wrong; the forecast does not flag staleness itself. A silent agent is a Phase 12 health problem (and an `AtmOffline` alert), not a forecasting one.
- **Recyclers** both deposit and dispense. Deposits below the replenishment threshold are ignored, so a recycler that is refilled by customer deposits is forecast to run out sooner than it will. That errs towards sending cash early.
- **Maintenance and closures** are not subtracted from availability (the Phase 3 maintenance window is not read here). An ATM in a planned closure with an outage alert counts as down.

## 5. Vendor differences

The analytics are vendor-independent: they read levels and alerts. Vendor differences arrive earlier, in how each service provider reports cash units (counts, capacity, minimum threshold, denomination), which the Phase 4 and 5 adapters normalise. Known risks for the data this phase depends on: a dispenser that reports counts only after a physical cash count, one that reports a "capacity" that is not the usable capacity, and one that reports no low threshold (then 0 is used and "low" means empty). The forecast is only as good as those numbers; check them on one ATM per vendor first.

## 6. Risks and mitigations

| Risk | Mitigation |
|---|---|
| A forecast is wrong and a van goes late. | Every forecast carries confidence and its basis; the range is shown; insufficient data gives no date. Validate against real replenishment records during a pilot. |
| A device reports wrong counts. | `DataQualityFlag` is set when the count exceeds capacity; implausible rises are treated as replenishment, never as negative demand. |
| The fleet query is slow at 10,000 ATMs. | Capped at 1000 cassettes and 200,000 alerts, one history point per hour, and it says when it cut the list. Measure before raising the caps. |
| Availability is flattered by alert gaps. | An ATM that stops reporting becomes `AtmOffline` through Phase 11, and that counts as down. |
| Risk score read as a probability. | It is named an indicator, with its reasons beside it. |
| History table growth. | One point per 10 minutes at most per cassette; the Phase 3 retention (25 months) already applies. |

## 7. Provisioning

1. Run `db/14_Analytics.sql` after `13_HostOperations.sql` (re-runnable; grants the ingest login EXECUTE on `core.usp_ReportCashLevels`).
2. Deploy the API and agent builds. The agent reports cash levels whenever `Transport:Enabled` is true, every `Transport:CashReportInterval` (default 5 minutes). Devices are created on the server from the first report, named by the agent's device id.
3. Optional API settings (section `Analytics`, all have defaults): `RateLookbackDays` 7, `MinSamples` 4, `MinSpan` 6 h, `WeekdayProfileMinDays` 14, `HorizonDays` 21, `FailureMinSeverity` 4, `OutageAlertTypes`, `RecurringMinCount` 3, `RecurringWindowDays` 30, `TargetCoverDays` 7, `SafetyMargin` 0.2. Invalid values stop the API at startup.
4. Give it two weeks before judging weekday patterns, and a month before judging recurrence.

## 8. Next

Phase 15: deployment guide.
