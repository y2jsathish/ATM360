# Phase 18O: enterprise reporting and dashboard screens

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: `FleetManagement:Reporting:Enabled` (with `FleetManagement:Enabled`). Project: `ATM360.FleetReporting`. Script: `db/29_FleetReporting.sql`.

## What it is

A small report framework over the other fleet modules. A report is a provider that returns a table of text cells. A renderer turns the table into CSV or JSON. A schedule runs a report on an interval and keeps the output in the database.

| Report id | Needs | Content |
|---|---|---|
| `asset-register` | always | One row per asset in scope, with no secrets and no financial fields |
| `fleet-health` | Capacity | Availability and counts by bank |
| `refresh-forecast` | Capacity | Refresh due by quarter against the plan |
| `compliance-summary` | Compliance | Score and per-control pass, fail and waived |
| `vendor-support` | Compliance | Models by vendor and end-of-support date |

A report whose module is off is not in the catalogue.

## Rules

- **Scope.** Providers read only through the fleet services, which apply the caller's bank, region and vendor scope. A schedule stores the widest scope it may use (bank, region, vendor). It can never read more than its creator could: an all-bank schedule needs an all-bank creator.
- **Output stays inside.** Nothing is emailed or pushed. Scheduled output is kept in `fleet.ReportRun` and fetched with `GET /api/v1/fleet/reports/runs/{id}/content`. Manual runs keep metadata only.
- **Limits.** `MaxRows`, `MaxOutputChars`, `MaxSchedulesPerBank`. A truncated result says so in its notes and flag.
- **CSV safety.** Every field is quoted and a cell that starts with `=`, `+`, `-`, `@`, tab or carriage return is prefixed with `'`. Plain signed numbers are left alone.
- **Scheduler.** Runs due schedules with each schedule's own scope. One failure does not stop the others. A missed window runs once, not once per missed period.
- No device, agent or Remote Operations reference (tested). Phase 17 is untouched.

## Endpoints (only mapped when enabled)

| Method and path | Role |
|---|---|
| `GET /api/v1/fleet/reports` | Viewer |
| `POST /api/v1/fleet/reports/{id}/run` (body: bank, region, vendor, format; `?format=Csv` also works) | Supervisor |
| `GET`, `POST /api/v1/fleet/reports/schedules` | Supervisor, Administrator |
| `POST /api/v1/fleet/reports/schedules/{id}/enable`, `/disable` | Administrator |
| `GET /api/v1/fleet/reports/runs`, `GET .../runs/{id}/content` | Supervisor |

## WPF screens

Four pages in the existing shell, added only when the server offers the fleet API: Fleet health (Viewer), Compliance, Capacity and Reports (Supervisor). A page whose module is off shows "not switched on for this server, or outside your access". Controls that could not be checked are shown as not checked, never as passed. The screens are read-only. Saving a report to a file is done through the API.

## Not verified

Nothing has been compiled or run. The SQL script and store, the scheduler job and the XAML views have never run. The XAML was written without a designer or Windows. See the [production checklist](../checklists/07-FLEET-MANAGEMENT-PRODUCTION-CHECKLIST.md).
