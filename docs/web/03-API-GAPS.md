# Backend gaps found, with proposed compatible extensions

None of these was implemented. Each would be an additive, backward-compatible read endpoint; anything that touches the schema needs your approval first.

| Id | Gap | Effect in the portal | Proposed extension |
|---|---|---|---|
| G-01 | No alert-severity count and no fleet connectivity time series | Overview shows severity from the latest 200 alerts; trend panel says "Not available" | `GET /fleet/summary` add `alertsBySeverity`; `GET /fleet/trends?metric=connectivity&bucket=hour&from&to` reading `core.AtmStatusHistory` (exists, no schema change) |
| G-02 | No fleet-wide hardware-fault trend | "Not available" | `GET /analytics/fault-trend?bucket=day&days=` over `alr.Alerts` (exists) |
| G-03 | `GET /atms` sorts by terminal id only; DTO lacks active-alert count and last event time | Column sort applies to the current page; two requested columns omitted | `sort`/`dir` parameters (allow-listed); add `activeAlerts` and `lastEventUtc` to `AtmSummaryDto` (additive) |
| G-04 | Events only per ATM | Events page needs a terminal | `GET /events?region&vendor&minSeverity&from&to&cursor` with the same scope filter |
| G-05 | Alerts have no assignee or comments | UI shows none, says so | Needs schema (assignee, comment table) and alert-engine review: **approval required** |
| G-06 | Quarantined ingest events not readable | Not shown | `GET /ingest/quarantine` for Supervisor, read-only |
| G-07 | Reliability takes only trailing days | Reports are trailing windows | `from`/`to` parameters on `/analytics/reliability` |
| G-08 | CIM and cash snapshots carry no replay/test flag | Portal cannot label replay data on cash pages (events do carry `Replayed`) | Add `source` to `cash-units` view |
| G-09 | No fleet-wide device list | Devices page is per ATM | `GET /devices?class&state&alarm` |
| G-10 | No administration API (users, scope, config) | Administration is read-only | Out of scope until requested |
| G-11 | Scoped users (region or vendor) cannot join `fleet`; portal falls back to polling | "Live (polling)" indicator | Portal could call `JoinRegion` per region; needs the user's region list from claims (small follow-up) |
| G-12 | No heartbeat push and no health-change push | Last heartbeat and score refresh by poll or on status change | `HeartbeatSeen` and `HealthChanged` hub messages |
