# Load and scalability test plan (not executed)

**No load test has been run. Nothing in this repository supports a capacity claim.** 100, 1,000, 5,000 and 10,000 ATMs are validation targets, not measured capacity.

## Environment
An isolated machine pair (API + SQL Server, and a load generator), never the DN200V lab database. SQL Server on a restored copy of the schema (`db/*.sql`), the API and the portal built in Release. Record CPU, RAM, disk and SQL edition for the report.

## Generator
`tools/ATM360.LiveLoad` simulates agents against the ingest API. It already exists; the plan below adds scenarios, not code, except where marked.

## Scenarios and what to record
| Id | Scenario | Measure |
|---|---|---|
| L1 | Seed 100 / 1,000 / 5,000 / 10,000 ATMs with 5 devices each; steady heartbeats (interval from agent config) | ingest p50/p95/p99, DB CPU, API CPU and memory |
| L2 | Portal pages under N concurrent operators (10, 50, 200): Overview, Fleet (page 1, sorted, filtered), Devices, Events (24 h), Alerts | per-endpoint p50/p95/p99, error rate, circuit memory per user |
| L3 | SignalR fan-out: operators joined to `fleet` while heartbeats and events flow; count `HeartbeatSeen`, `AtmStatusChanged`, `EventsAccepted` | messages/s per node, delivery latency (server send to client receive), dropped connections |
| L4 | Reconnect storm: restart the API with 200 connected operators | time until all are back and resynchronised, load spike on `/atms` and `/fleet/summary`, rate limiter responses |
| L5 | Query plans for `/devices`, `/events`, `/atms?sort=...`, `/fleet/trends`, `/analytics/fault-trend`, quarantine at 10,000 ATMs | actual plans, logical reads, any scans on `HardwareEvents`; compare with and without `include=activity` |
| L6 | Large exports (10,000 rows) from the browser | time, API calls, browser memory |
| L7 | IIS soak, 8 h: pool recycle, memory growth, circuit count | memory slope, recycle count, errors |
| L8 | Rate limit: 600 requests/min per user | behaviour at and above the limit, operator-visible message |

## Known suspects to look at first
- One `HeartbeatSeen` per heartbeat to the `fleet` group: at 10,000 ATMs this is a high-rate broadcast to every joined operator. If it dominates, options are server-side batching (for example once per ATM per 10 s) or sending it only to ATM-level groups. **Decide from measurements, not now.**
- `GetFleetSummary` is cached for `FleetSummaryCacheSeconds`; `/devices` and `/atms` count the whole filtered set on every page.
- `lastEventUtc` scans the event table; it is opt-in for that reason.
- Blazor Server holds state per circuit; memory per operator must be measured.

## Reporting rules
Every number comes from a run, with configuration, date, and raw output attached. Failures and bottlenecks are listed as found. Recommendations are separated from measurements.
