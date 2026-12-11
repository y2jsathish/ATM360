# Phase 18K and 18L: fleet health and capacity planning

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: `FleetManagement:Capacity:Enabled` (with `FleetManagement:Enabled`). Project: `ATM360.CapacityPlanning`. Script: `db/28_FleetHealth_Capacity.sql`.

## What it is

- **Fleet health (18K):** roll-ups of the live status that the Status Projection already stores in `core.ATM`, joined to the asset repository so the numbers can be cut by bank, region and vendor, with availability, the longest current outages, and assets that have no terminal id or no status. Health snapshots per bank (optional job) give a trend.
- **Capacity planning (18L):** a growth forecast (additions and removals per month from the asset records, projected with the average net change) and a refresh forecast (which assets fall due for replacement, by quarter and bank) compared with the bank's own refresh plans.

## What it is not

- It **does not recompute or override live status.** Status stays the Status Projection's job: this project selects `Connectivity`, `Operational` and `StatusSinceUtc` from `core.ATM` and nothing else. It never contacts a terminal. The project references only fleet projects (tested), and the two status enums are tested to keep the stored reference values.
- Forecasts are arithmetic on records, not a prediction model. They are only as good as the commissioning dates and vendor model dates entered (18A, 18M).
- No financial wording or fields (tested).

## Health

| Class | Meaning |
|---|---|
| InService, Degraded | Connected and reporting that state |
| OutOfService | Connected and out of service |
| Disconnected, Silent | Connectivity lost, or heartbeat late |
| Maintenance | Operational state Maintenance, or the asset itself is in Maintenance |
| Unknown | Status exists but is not usable |
| NoStatus | The asset has a terminal id but no status row |
| Unlinked | An Active asset with no terminal id (nothing to read) |

Only operational assets (Active or Maintenance) are counted. **Availability** is (InService + Degraded) divided by those plus OutOfService, Disconnected and Silent, as a percentage. Maintenance, Unknown, NoStatus and Unlinked are left out and shown on their own, so missing data never looks like good or bad health. It is null when nothing can be counted.

## Forecasts

- **Growth:** additions are counted in the month an asset was commissioned (or created if it never was); removals in the month an asset last changed after reaching Decommissioned or Disposed (approximate). The projection adds the average net change of the last `GrowthMonths` complete months to today's operational count.
- **Refresh:** an operational asset falls due at the earlier of `RefreshAgeYears` after it was commissioned (or received) and its model's end-of-support date (from 18M). Assets already due are "Overdue". Each bank can record planned units per quarter (`fleet.RefreshPlan`, one row per bank, year and quarter); the gap is due minus planned, so a positive gap is unplanned.

## Endpoints (under `/api/v1/fleet`)

| Path | Role | Purpose |
|---|---|---|
| GET `/health` | Viewer | Roll-up (`bank`, `region`, `vendor`) |
| GET `/health/snapshots` | Supervisor | Saved roll-ups |
| POST `/health/snapshots` | Administrator | Save one snapshot per bank now |
| GET `/capacity/growth` | Supervisor | Growth history and projection (`bank`, `months`) |
| GET `/capacity/refresh` | Supervisor | Refresh forecast with planned units and gap |
| GET `/capacity/plans` | Viewer | Refresh plans |
| POST `/capacity/plans`, PUT `/capacity/plans/{id}` | Administrator | Create, update (`expectedRevision`) |

Records outside the caller's scope are not read; a plan for a bank outside the scope is refused.

## Settings

`FleetManagement:Capacity`: `Enabled`, `MaxAssets` (150000, bounds one report), `RefreshAgeYears` (7), `ForecastQuarters` (8), `GrowthMonths` (6), `SnapshotInterval` (`00:00:00` is off). Invalid values stop startup with all problems listed.

## Data

`fleet.HealthSnapshot` (append-only) and `fleet.RefreshPlan`. No row is deleted. Live status is not copied anywhere.

## Not verified

Nothing has been compiled or run: the build environment has no .NET SDK or SQL Server. `SqlFleetStatusSource`, `SqlCapacityStore` and the snapshot job have no automated tests against a database, and nothing has been timed at 100,000 or more assets (reports page through the repository 500 at a time, and the status read is one query over `core.ATM`).
