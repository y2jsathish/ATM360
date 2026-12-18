# Backend gaps G-01 to G-12: tracker (updated for portal 0.2.0-dev)

Status words: **Implemented** = code written, builds, pure-logic tests executed; SQL-backed endpoint tests are written but were **not executed** (no SQL Server in the build environment, see 06-TEST-REPORT.md). **Design only** = needs approval before any code. Nothing here is deployed to the lab; the running ATM360.Api must be updated by the operator (README-INSTALL.md, "Portal and API versions").

| Id | Gap | Status | Where |
|---|---|---|---|
| G-01 | No alert-severity counts, no fleet connectivity trend | **Implemented** | `GET /fleet/summary` adds `alertsBySeverity`; new `GET /fleet/trends` |
| G-02 | No fleet hardware-fault trend | **Implemented** | new `GET /analytics/fault-trend` |
| G-03 | `/atms` sorts by terminal only; no active-alert count or last event | **Implemented** | `sort`, `dir`, `include=activity`; `activeAlerts`, `lastEventUtc` on `AtmSummaryDto` |
| G-04 | Events per ATM only | **Implemented** | new `GET /events` |
| G-05 | Alert assignment, comments, aging, escalation | **Implemented in 0.3.0-dev, not yet applied to the lab database** | 08-ALERT-WORKFLOW-DESIGN.md (section "As built") |
| G-06 | Quarantined ingest events unreadable | **Implemented, needs a database permission that is not granted** | new `GET /ingest/quarantine`; `db/optional/Grant-QuarantineRead.sql` (not applied) |
| G-07 | Reliability only trailing days | **Implemented** | `from`, `to`, `vendor` on `/analytics/reliability` |
| G-08 | Cash snapshots carry no provenance | **Server and portal implemented in 0.4.0-dev, database script not applied; agent change not started** | 09-CIM-AND-CASH-PROVENANCE-PLAN.md |
| G-09 | No fleet-wide device list | **Implemented** | new `GET /devices` |
| G-10 | No administration API | Unchanged, out of scope | |
| G-11 | Scoped users cannot join the `fleet` hub group | Open (small follow-up) | portal falls back to polling; see below |
| G-12 | No heartbeat or health push | **Implemented** | hub messages `HeartbeatSeen`, `HealthChanged` |

## Per-gap assessment

Columns follow the eight points you asked for. "Compat" is backward compatibility.

### G-01 / G-02 / G-07 analytics
- **Existing:** `AtmStatusHistory` (core), `alr.Alerts`, `ReliabilityCalculator`, `AlertRows` helper, `FleetSummary` already counted open alerts by severity internally.
- **Missing:** exposing severity counts, a time series, a custom window.
- **API:** `alertsBySeverity` (new optional property, last on the record); `GET /fleet/trends?from&to&bucket=hour|day&region&vendor`; `GET /analytics/fault-trend?from&to&bucket&region&vendor`; `/analytics/reliability?from&to&vendor` next to `days`.
- **Windows:** `[from, to)` UTC, from inclusive, to exclusive, at most 365 days, not in the future, at most 2,000 points. With neither `from` nor `to`, reliability keeps its original "trailing days ending now" behaviour.
- **Formulas:** unchanged. Availability, MTBF, MTTR and health are still computed by the existing calculators; the endpoint only supplies the window and an optional vendor filter.
- **Trend honesty:** connectivity is rebuilt from `AtmStatusHistory` transitions. An ATM whose state at an instant is not recorded (for example no change in the window and `StatusSinceUtc` is later than that instant) counts as `noHistory`, never as Connected. Limitation: an ATM that changed state in the window is assumed to have been in that change's previous state from the start of the window.
- **UI:** Overview 24 h connectivity line; Analytics trends, custom period, CSV of the reliability table. Where the API lacks the route the page says "Not available".
- **DB:** none. **Security:** same scope filter as every read. **Tests:** pure calculator and window tests executed; endpoint tests need SQL.
- **Compat:** additive. The OpenAPI snapshot test shows additions only.

### G-03 fleet grid
- **API:** `sort` in `terminal, vendor, region, connectivity, health, operational, heartbeat` (allow-list, unknown value is a 400, never ignored); `dir=asc|desc`; terminal id is always the final tie-break so pages are stable. `activeAlerts` is returned always (one grouped query for the page's ATMs). `lastEventUtc` only with `include=activity`, bounded to the default event window, because it scans the event table.
- **Not done:** sorting by `activeAlerts` or `lastEventUtc` across the whole set (would need a join on every request); the requested sort list does not include them.
- **Ordering note:** connectivity, operational and health sort by their stored code (the order of the reference tables), health by score.
- **Compat:** two optional trailing properties; old clients ignore them.

### G-04 events
- `GET /events?terminal&vendor&region&device&type&minSeverity&origin=live|replayed|all&from&to&limit&cursor`. Time range required by default (24 h) and capped at the existing maximum window. The cursor carries `(occurredUtc, atmId, sequence)`: the per-ATM cursor was not unique across ATMs. Replayed events are flagged and filterable and are never re-sent. No new event records.

### G-05 alert workflow: implemented (0.3.0-dev). Needs `db/33_AlertWorkflow.sql` applied first; see the design document, section "As built".

### G-06 quarantine
- Table `evt.QuarantinedEvents` exists and holds **metadata only by design** (reason, details text, hash, length). The portal therefore cannot show the original device name, event type or event time and says so; it does not invent them.
- The documented `atm360_api` database role has **no SELECT** on that table. The endpoint returns 503 with a clear message until `GRANT SELECT ON evt.QuarantinedEvents TO atm360_api` is applied. That grant is a database permission change and is **not applied**; the script is in `db/optional/`.
- Supervisor policy. Rows with no ATM (unknown terminal) are visible only to an unrestricted scope. Read-only: no replay, release or delete exists anywhere in the code.

### G-08: server and portal built (0.4.0-dev); needs `db/34_CashProvenance.sql`; the agent still sends no source. See the design document, "As built".

### G-09 devices
- `GET /devices?terminal&vendor&region&deviceClass&state&alarm&observedFrom&observedTo&search&sort&dir&page&pageSize`. State and alarm are separate columns; raw XFS code and vendor detail are passed through; open alert count and highest severity per device. New device classes need no change (any class in `ref.DeviceClass`).

### G-11 scoped users and the fleet group
Still open. A region-restricted user cannot join `fleet`, so the portal polls for them. The hub already supports `JoinRegion`; the portal change needs the user's region list from claims. Small follow-up, not done.

### G-12 hub messages
- `HeartbeatSeen {terminalId, region, seenUtc, sequence}` after the API stores a heartbeat; `HealthChanged {terminalId, region, score, state, previousState, algorithmVersion, calculatedUtc}` after the existing scorer stores a changed score or state (an optional sink on the health engine; the scorer itself is unchanged). Both go to exactly the groups status changes already use, so scope rules are the existing ones. The portal drops duplicates and older messages per terminal and ignores implausible future times. Volume note: one `HeartbeatSeen` per heartbeat; at large fleet sizes this is the message to watch in load tests (10-LOAD-TEST-PLAN.md).
