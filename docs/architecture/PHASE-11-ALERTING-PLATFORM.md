# ATM360 – Phase 11: Alerting Platform

| | |
|---|---|
| **Phase** | 11 |
| **Builds on** | Phase 3 (alr schema), 6/7 (ConditionRaised / ConditionCleared events), 9 (API, alert operator endpoints), 10 (dashboard hub) |
| **Deliverables** | This document; `db/11_Alerting.sql`; `src/Alerting/ATM.Alerting.Core` (pure decisions); `src/Alerting/ATM.Alerting.Engine` (SQL engine, dispatcher, email and webhook senders, health check); wiring in `ATM360.Api` (`Alerting:Enabled`, off by default); `HubAlertSink`; 88 new tests |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK, real SQL Server 2022) | **Not** verified here |
|---|---|
| Decision library unit tests: rule matching, severity matrix, dedup keys, flap damping, parent/child suppression, escalation planning, notification routing and dedup keys, retry policy, payload codec. | **A real SMTP server.** Email goes through an `ISmtpTransport` seam; tests use a fake. TLS, authentication and provider throttling are untested. |
| Engine tests against the real database: raise, recurrence, clear plus hold, quiet resolve, reopen, maintenance and parent suppression and release, escalation, silent-ATM sweep and mass-silence guard, exactly-once on restart and poison events, leader election with a SQL application lock. | **A real webhook receiver over TLS.** HMAC signing, HTTPS-only, no-redirect and status handling are tested against a fake handler. |
| Dispatcher tests: lease claim without double send, retry and backoff, permanent failure, dead-letter plus audit record, health. | **Leader failover across machines** and the dashboard push from a node other than the one browsers are connected to. |
| Role isolation: all engine tests also pass as the least-privileged `atm360_worker` login; that login cannot delete alerts or write audit tables, and `atm360_api` cannot read channels, outbox or escalation steps. | **Load and alert storms.** No rate limiting exists (see risks). |
| Two end-to-end tests: ingest API to engine to operator read, acknowledge with ETag (stale tag returns 412), auto-resolve; and operator-resolved alert reopened inside the flap window. | **A management UI or API for rules, channels and escalation steps.** They are managed by SQL until Phase 13. |
| Whole solution builds without warnings; OpenAPI snapshot unchanged. | **Vendor-specific rules.** The 13 seeded rules are vendor-neutral (the condition names the Phase 6/7 pipeline emits). DN, NCR, Hyosung, GRG and OKI differences are expressed with `VendorType` on a rule but none are seeded. |

One existing agent host test (`The_whole_agent_starts_records_its_lifecycle_and_stops_cleanly`) is an occasional timing flake that predates this phase; I have not found its cause.

## 1. Architecture decisions

| Decision | Why |
|---|---|
| **Pure decision library plus a thin SQL engine.** | Every judgement (does a rule match, what severity, reopen or new, who is notified) is a function with no I/O and is unit tested exhaustively. The engine only loads facts and applies the decision. |
| **Runs inside the API process, off by default** (`Alerting:Enabled`), as one leader chosen with a SQL application lock (`ATM360.AlertEngine`) on a dedicated non-pooled connection; standbys retry every 15 s. | No new deployment unit before Phase 15, and failover without an external coordinator. Trade-off: the live push to the dashboard reaches only browsers on the leader node (a backplane is a Phase 13/15 item). |
| **Reads `evt.HardwareEvents` by a (ReceivedUtc, EventId) cursor** held in `alr.EngineCheckpoint`; each event is handled in one transaction that also advances the cursor. | Exactly-once effect without a message queue. A 5 s settle delay covers events that commit slightly out of order. |
| **Rules are data** (`alr.AlertRules`), matched on event type plus the `condition` attribute, optional device class, vendor and minimum severity. | Operations can change thresholds and wording without a release. |
| **Severity matrix**: rule base severity (or the event's) plus a site criticality uplift (Standard 0, High +1, Critical +2, capped at 5). | A cash-low at a critical airport site outranks the same at a branch. |
| **Dedup key** `A{atm}:R{rule}[:D{device}]` with a unique filtered index on active alerts. | A repeating fault is one alert with an occurrence count. Phase 3's `UQ_Alerts_OpenDedupe` also applies, so two rules must not share an AlertType on one device. |
| **Flap damping**: a recently resolved alert is reopened rather than duplicated; notifications are held once reopens reach the rule's threshold inside its window. | Stops a sensor that toggles every minute from paging staff all night. |
| **Parent/child suppression**: ATM silent and device unreachable suppress the alerts below them; released and announced when the parent ends. | One page for "ATM offline", not twelve for what its devices stopped reporting. |
| **Maintenance windows** from `core.ATM` suppress new notifications and are released afterwards. | Planned work is not an incident. |
| **Silent-ATM sweep** through `usp_GetSilentAtms`, with a mass-silence guard (at least 30% and 20 ATMs silent: raise no offline alerts, report health Degraded). | When the network or the server is the problem, thousands of "ATM offline" alerts are noise and hide the cause. |
| **Stale events** (over 15 minutes old when first seen) are recorded but not announced. | A branch coming back online after a day must not page staff about yesterday. |
| **Auto-resolve** after the device reports the clear and a hold passes (default per rule), or optionally after a quiet period. | A cleared fault that nobody closes is an alert queue nobody trusts. |
| **Escalation ladder** (`alr.EscalationSteps`) for unacknowledged alerts, one level per step. | Acknowledgement stops the clock. |
| **Transactional outbox** (`alr.NotificationOutbox`): the notification row is written in the same transaction as the alert change. | No alert without its notification and no notification for a rolled-back alert. |
| **Lease-based dispatch** (ROWLOCK, READPAST, UPDLOCK), jittered doubling backoff, 8 attempts, then Dead plus an audit record `NotificationFailed`. 4xx is permanent except 408, 409, 425, 429. | Several nodes can dispatch safely; a dead receiver does not block others; failures are visible. |
| **Webhook**: HTTPS only, no redirects, body signed with HMAC-SHA256 over `timestamp.body` in `X-ATM360-Signature`, with delivery id and timestamp headers. Secrets come from configuration (`Alerting:Secrets:*`), never the database. SMTP password from `Alerting:Smtp:Password`. | A receiver can verify origin and reject replays; a database leak reveals no credentials. |
| **Least privilege**: the engine uses `ConnectionStrings:Worker` (role `atm360_worker`). It cannot delete alerts or write audit tables directly. | A defect in the engine cannot rewrite history. |

### Component view

```mermaid
flowchart LR
  subgraph ATMs
    AG[ATM agent<br/>Phase 8/9b]
  end
  subgraph API[ATM360.Api process]
    ING[Ingest API<br/>Phase 9]
    ENG[Alert engine<br/>leader only]
    DSP[Notification dispatcher]
    HUB[Dashboard hub]
  end
  subgraph SQL[SQL Server]
    EV[evt.HardwareEvents]
    AL[alr.Alerts + History]
    ST[alr.AlertEngineState]
    CK[alr.EngineCheckpoint]
    OB[alr.NotificationOutbox]
  end
  AG -->|events| ING --> EV
  EV -->|cursor read| ENG
  ENG -->|one tx per event| AL
  ENG --> ST
  ENG --> CK
  ENG --> OB
  ENG -->|IAlertChangeSink| HUB
  OB -->|lease claim| DSP
  DSP -->|SMTP| MAIL[Email]
  DSP -->|HTTPS + HMAC| WH[Webhook]
```

### Alert lifecycle

```mermaid
stateDiagram-v2
  [*] --> Open: rule matches ConditionRaised
  Open --> Open: recurrence adds occurrence
  Open --> Acknowledged: operator
  Open --> Suppressed: parent alert or maintenance
  Suppressed --> Open: parent ends, notified as Released
  Open --> Resolved: clear + hold, or quiet time
  Acknowledged --> Resolved: clear + hold
  Resolved --> Open: recurs inside flap window, same alert reopened
  Resolved --> [*]
```

### Notification delivery

```mermaid
sequenceDiagram
  participant E as Engine
  participant DB as SQL
  participant D as Dispatcher
  participant S as Email/Webhook
  E->>DB: BEGIN, change alert, write outbox row, advance cursor, COMMIT
  D->>DB: claim due rows (lease, READPAST)
  D->>S: send
  alt success
    D->>DB: mark Sent
  else retryable (5xx, 429, timeout)
    D->>DB: reschedule, jittered backoff
  else permanent or 8 attempts
    D->>DB: mark Dead + audit NotificationFailed
  end
```

## 2. ATM considerations

- **Cash and paper**: separate Low and Empty/Out rules, so replenishment can be planned before the ATM goes out of service. Criticality uplift raises severity at important sites (see `db/11_Alerting.sql` for each rule's base severity).
- **Security**: Tamper, safe door open and suspected fraud are rules seeded with Critical base severity; flap thresholds are per rule, so a rule you do not want damped keeps FlapThreshold high.
- **Connectivity**: ATMs on cellular links drop and return; flap damping, the silent sweep and the mass-silence guard exist for that.
- **Service windows**: cash-in-transit and engineer visits open maintenance windows; alerts raised inside are suppressed, then released if they persist.
- **Vendors**: the rules read the normalised conditions produced in Phases 6 and 7, so DN, NCR, Hyosung, GRG and OKI share one rule set. A vendor that reports a condition differently gets its own rule with `VendorType` set.

## 3. Risks and known caveats

| Risk or caveat | Mitigation or status |
|---|---|
| Engine and dashboard push live in the API process; the push is single-node. | Documented; the database state is always correct and the dashboard polls. Backplane is later work. |
| `IX_HwEvents_Received` probes every partition of the events table. | Acceptable at current volumes; revisit with Phase 15 sizing. |
| The settle delay assumes commits arrive within 5 s of each other. | Configurable; the checkpoint design means a longer delay is safe. |
| Escalation does not restart after an operator reopens or unsuppresses an alert. | Known; to be decided with Phase 13 operations. |
| History has one row per occurrence. | Bounded by flap and dedup; archive policy is Phase 13. |
| An operator's ETag goes stale whenever the engine updates the alert (412). | By design: the operator must see what the engine did. |
| No alert-storm rate limit per channel. | Not built. Mass-silence guard covers the common case only. |
| Severity does not rise on escalation (the level lives in engine state). | Deliberate, keeps operator-visible severity stable. |
| First install begins reading at script-run time. | Events from before installation are not alerted. |
| Channels, rules and steps are edited by SQL. | Management API and UI are Phase 13. |

## 4. Provisioning

1. Run `db/11_Alerting.sql` after `db/07_Security.sql`.
2. Create the worker login in role `atm360_worker`; set `ConnectionStrings:Worker`.
3. Set `Alerting:Enabled=true`. Provide `Alerting:Smtp:*` (password via environment or vault) and `Alerting:Secrets:<SecretName>` for each webhook channel.
4. Insert channels into `alr.NotificationChannels` (webhook targets must be HTTPS, with no query string) and optional steps into `alr.EscalationSteps`.
5. Watch the `alerting` health check: it reports the leader, last cycle, the outbox backlog and dead rows, and Degraded during a mass silence.

## 5. Next

Phase 12, health scoring, builds on these alerts as one input. I will not start it until you approve.
