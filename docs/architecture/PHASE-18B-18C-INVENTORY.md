# Phase 18B and 18C: hardware and software inventory, plus the asset API

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default (`FleetManagement:Enabled`, then `FleetManagement:Inventory:Enabled`).

## Where the data comes from

No new agent protocol. The platform already holds the parts of every terminal (`core.ATMDevice`: class, manufacturer, model, serial, firmware) and its host versions (`core.HostTelemetry`: OS, BIOS, XFS manager, management engine; `core.ATM.AgentVersion`). For assets that are linked to a monitored terminal, a background job reads two views (`fleet.vw_ReportedComponents`, `fleet.vw_ReportedHostVersions`) in batches of 500 assets by default, compares each report with what is stored, and writes the new state and the changes in one transaction. It never contacts a terminal.

```mermaid
flowchart LR
  A[Agent] --> T[(core.ATMDevice / core.HostTelemetry)]
  T --> V[fleet.vw_Reported* views]
  V --> S[SqlInventorySource]
  S --> J[InventorySyncJob]
  J --> D[InventoryDiffer]
  D --> I[(fleet.HardwareComponent / SoftwareItem / InventoryChange)]
  I --> API[/api/v1/fleet/.../]
```

## Rules

- A part no longer reported is marked removed, not deleted; if it returns, that is logged as an addition.
- A missing value in a report means "no information", never "changed to nothing".
- A report older than stored data is ignored.
- Serial changes, firmware changes, version changes, additions and removals are written to an append-only log.
- Components and software are limited to class, make, model, serial, firmware and version. There is no field for what a part holds or handles. `InventoryBoundaryTests` check the model and the script.
- Version comparison reads versions as runs of digits ("V1.02.B3" is 1, 2, 3).

## Endpoints (all under `/api/v1/fleet`)

| Route | Role | Notes |
|---|---|---|
| `GET /assets`, `GET /assets/{id}`, `GET /assets/{id}/history` | Viewer | Keyset paged (`after`, `size`). Filter by bank, region, vendor, state, text. Scoped by bank, region and vendor claims. Out-of-scope reads as 404. |
| `POST /assets`, `PATCH /assets/{id}`, `POST /assets/{id}/state`, `POST /assets/{id}/terminal` | Administrator | Every write carries the version it was based on; a stale one is 409. |
| `GET/POST /banks`, `/banks/{bank}/regions`, `/banks/{bank}/sites` | Viewer / Administrator | |
| `GET /assets/{id}/inventory` | Viewer | Parts, software and recent changes. |
| `GET /inventory/versions`, `GET /inventory/firmware` | Supervisor | Version spread and firmware groups over what the caller may see. |
| `GET /reconciliation`, `POST /reconciliation/apply` | Supervisor / Administrator | All-bank scope only (terminals carry no bank). Apply links only exact matches. |

### Moves that need a second approver

Moving an asset to Decommissioning, Decommissioned, Disposed or Lost needs an approver who is a different, authenticated person. A name typed into a request body would not be a control, so the API refuses these moves with 403 until the approval workflow exists (18H decommissioning and 18N change management). The service and database rules for them are in place and tested.

## Scale notes (100,000+ ATMs)

- The sync reads in key order with bounded batches and no cross-batch locks. The default interval is 15 minutes.
- The first version does one read and one write per asset per run. That is fine for thousands of assets; at 100,000 the run will take a long time and will write mostly unchanged rows. A content-hash skip (do not write when nothing changed) is the planned fix and is not built yet. Until then raise `Interval` for very large fleets.
- Summaries (`versions`, `firmware`) page the visible asset ids and query in chunks of 1,000 ids. Views `fleet.vw_SoftwareVersionSummary` and `fleet.vw_FirmwareSummary` are provided for reporting (18O) and are not yet used by the API.

## Not verified

Nothing here has been compiled or run, and neither SQL script has been run on a SQL Server (no .NET SDK, SQL Server or Windows in the build environment). No real terminals or vendor lab were involved. The SQL stores in `ATM360.Fleet.Sql` have no automated tests yet.
