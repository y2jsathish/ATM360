# API capability matrix: what each portal page uses

Source of truth: `docs/api/openapi.v1.json` and the endpoint files under `src/Server/ATM360.Api/Endpoints`. "Min role" is the policy on the endpoint; every call is additionally scoped to the caller's regions and vendors.

| Portal page / feature | API call | Min role | Covered | Notes |
|---|---|---|---|---|
| Overview KPIs and distributions | `GET /fleet/summary` | Viewer | Yes | Cached 5 s server side. Gives totals by connectivity, health, operational, region, vendor, open and critical alerts. |
| Overview: alert severity | `GET /alerts?state=Live&pageSize=200` | Viewer | Partial | Severity split is computed from the latest 200 live alerts and labelled so. Needs G-01 for an exact count. |
| Overview: disconnected list | `GET /atms?connectivity=Disconnected` | Viewer | Partial | API orders by terminal id; the portal sorts the returned page by `statusSinceUtc`. |
| Overview: repeated faults, device categories | `GET /analytics/recurring-faults` | Viewer | Yes | "Device categories" is the count of recurring faults grouped by device. |
| Overview: connectivity and fault trends | none | n/a | **No** | G-01, G-02. Shown as "Not available". |
| Fleet grid | `GET /atms` (region, vendor, operational, connectivity, health, search, page, pageSize) | Viewer | Partial | Server-side paging (max 200). Sort is by terminal id only (G-03); sorting other columns sorts the current page and says so. Active-alert count and last hardware event per ATM are not in the list DTO (G-03). |
| Fleet CSV export | `GET /atms` paged | Viewer | Yes | Pages through up to 10,000 rows with the current filters. |
| ATM detail header, devices, inventory, operational info | `GET /atms/{id}` | Viewer | Yes | Devices carry `Status` (state, alarm, raw XFS code, tamper, doors, observed time). |
| ATM alerts | `GET /alerts?terminalId=` | Viewer | Yes | |
| ATM events | `GET /atms/{id}/events` (from, to, minSeverity, type, limit, cursor) | Viewer | Yes | Window at most 31 days; cursor paging. |
| Connectivity history | `GET /atms/{id}/status-history` | Viewer | Yes | |
| Health history | `GET /atms/{id}/health-history` | Viewer | Yes | |
| Cash: dispenser/recycler units | `GET /atms/{id}` (cassettes), `GET /fleet/cash-attention`, `GET /atms/{id}/cash-history` | Viewer | Yes | `cash-attention` returns at most 500 rows, worst first. |
| Cash: CIM units | `GET /atms/{id}/cash-units` | Viewer | Contract ready | Empty today: Agent 0.3.x does not publish. UI shows "Not available". |
| Cash: forecast | `GET /atms/{id}/forecast`, `GET /analytics/cash-outlook` | Viewer | Yes | Labelled "calculated from history". |
| Alerts list and detail | `GET /alerts`, `GET /alerts/{id}` | Viewer | Yes | Includes audit history. |
| Acknowledge, resolve | `POST /alerts/{id}/acknowledge`, `/resolve` | Operator | Yes | Sends `If-Match` with the alert ETag; a 412 reloads the alert. |
| Suppress is not exposed in the UI; unsuppress, reopen | `POST /alerts/{id}/unsuppress`, `/reopen` | Supervisor | Yes | Suppress needs a window and reason; left to WPF in this release. |
| Alert assignment, comments | none | n/a | **No** | G-05. |
| Events across the fleet | none | n/a | **No** | G-04. Events page is per ATM. |
| Quarantined events | none | n/a | **No** | G-06. |
| Analytics: availability, MTBF, MTTR, downtime | `GET /analytics/reliability` (days 1-365, groupBy none/region/vendor/atm, region) | Viewer | Yes | Trailing window ending now (G-07). |
| Reports (daily, weekly, monthly, CSV) | same | Viewer | Partial | 1, 7, 30 or custom N days; no arbitrary start/end (G-07). |
| System health | `GET /health/ready` (anonymous), `GET /live/presence` | Supervisor for presence | Yes | Not-ready means the API cannot reach SQL Server. |
| Live updates | hub `/hubs/dashboard` | Viewer | Yes | See assessment section 3. |
| Administration | none | n/a | Read-only | G-10. |

Endpoints deliberately **not** used: all `/ingest/*`, `/operations/*` (remote commands), `/fleet/*` firmware, certificate, compliance, change and case endpoints.


## Added in 0.2.0-dev

| Portal page / feature | API used | New or existing |
|---|---|---|
| Hardware devices (fleet) | `GET /devices` (filters, sort, paging) | new |
| Events (fleet, replay filter, live) | `GET /events` + hub `EventsAccepted` | new route, existing hub message |
| Quarantine (Supervisor+) | `GET /ingest/quarantine` | new, needs a database permission (not granted) |
| Fleet grid sort, active alerts, optional last event | `GET /atms?sort&dir&include=activity` | extended |
| Live heartbeat and health on Fleet and ATM detail | hub `HeartbeatSeen`, `HealthChanged` | new messages |
| Overview severity, 24 h connectivity trend | `GET /fleet/summary` (`alertsBySeverity`), `GET /fleet/trends` | extended and new |
| Analytics trends, custom period, vendor | `GET /analytics/fault-trend`, `/analytics/reliability?from&to&vendor` | new and extended |
