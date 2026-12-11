# Fleet management: deployment guide (Phase 18)

Covers 18A to 18O. Nothing here has been run against a real SQL Server, identity provider or ATM, and the solution has never been compiled: build and test it first. Short version of the switches is in `deploy/fleet/README.md`.

## 1. What you deploy

| Part | Where |
|---|---|
| Fleet libraries (`src/Fleet/*`) and `ATM360.Fleet.Sql` | Inside the existing API host. No new service. |
| Scripts `db/21` to `db/29` | The existing ATM360 database, after scripts 1 to 20 |
| WPF pages | The existing dashboard. They appear only when the server offers the fleet API |

No agent, gateway or terminal change is needed. Fleet code has no path to a terminal.

## 2. Before you start

1. Build the solution and run all test projects on a machine with the .NET SDK. Fix whatever fails first.
2. Back up the database. Apply scripts on a copy first.
3. Decide the bank, region and vendor claims your identity provider will issue (`atm360_bank`, plus the existing region and vendor claims, or the all-scope claim). A user with no scope sees nothing.

## 3. Database

Apply in order with `sqlcmd -b -I -v DatabaseName=ATM360 -i <file>`: `21_AssetRepository`, `22_Inventory`, `23_Firmware_Configuration`, `24_Certificates`, `25_Provisioning`, `26_Release_Change`, `27_Compliance_Vendors`, `28_FleetHealth_Capacity`, `29_FleetReporting`, then `99_Validate`. Each is re-runnable. Roles `atm360_api`, `atm360_worker`, `atm360_ingest`, `atm360_auditor`, `atm360_dba_ops` must exist (earlier scripts create them). No script grants DELETE.

## 4. Switch features on, one at a time

Merge `deploy/fleet/appsettings.Fleet.example.json` into the API settings. Everything is `Enabled: false`. Enable in this order and check each before the next:

1. `FleetManagement:Enabled` (18A, assets, banks, regions, sites, reconciliation)
2. `Inventory` (18B/18C), `Firmware` (18D/18E), `Certificates` (18F)
3. `Provisioning` (18G/18H, and 18I/18N changes and releases)
4. `Compliance` (18J/18M)
5. `Capacity` (18K/18L)
6. `Reporting` (18O)

Background jobs start only when their interval is above zero: inventory sync, compliance snapshots, health snapshots, report scheduler. Start with long intervals and watch database load.

## 5. Scale (100,000+ assets)

- Lists use keyset paging. Roll-ups and reports load assets in pages up to `MaxAssets` or `MaxRows`; a result that hit the limit says it was truncated. Raise limits only after timing a run.
- Run snapshot and scheduler jobs on one API instance, or accept that two instances may both run due work (reports and snapshots are safe to repeat; check this on your topology).
- Multi-bank isolation is by scope in every query. Use one database for all banks only if your regulator allows it, otherwise deploy one per bank.

## 6. Verify after each step

- `GET /api/v1/fleet/assets` as a user of bank A returns only bank A.
- A Viewer cannot write. An Administrator cannot approve their own case.
- With a feature off, its endpoints return 404 and `docs/api/openapi.v1.json` is unchanged.
- Phase 17 tests (`ProhibitionGuard`, command allow-list) pass unchanged.

## 7. Roll back

Turn the feature off in settings and restart. The tables stay and are harmless. Scripts only add objects, so no data is lost by turning off.

## 8. Not verified

Compilation, all unit and integration tests, every SQL script and store, the background jobs, the WPF views on Windows, load at 100,000 assets, and behaviour with a real identity provider.
