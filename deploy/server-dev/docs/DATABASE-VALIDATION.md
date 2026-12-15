# Database validation (Phase S3)

Executed against **SQL Server 2022 (16.0.4335, Linux container)**, disposable database, never a production one.

| Check | Result |
|---|---|
| Order: manifest `00-09` first install, `11` first install, `12-31` re-runnable, `99` validate | Create run completed with the repository's own `Deploy-Database.ps1 -Mode Create`; Upgrade run (`-Mode Upgrade`) completed |
| Required schemas, tables, FKs (all trusted), indexes, procedures, roles | `sql\Verify-Database.sql`: all checks PASS |
| Migration history | The scripts keep no history table; `Verify-Database.sql` checks that each phase script's objects exist. Upgrade re-runs `12-31` and `99` safely (executed twice). |
| CashAcceptor device class (`ref.DeviceClass` 8) | Present from `01_Schemas_and_Reference.sql` on a new install; `30_CashAcceptor_DeviceClass.sql` adds it to an older database (it is now in the manifest and has the `USE` header the others have). |
| `db\tests\Smoke_Tests.sql` | 13 of 13 PASS |
| SQL-backed test suites (were skipped before) | ATM.Api.Tests 313 pass, 4 skipped (incl. 8 new CIM tests; run on its own: the SQL-backed suites share one database and must not run in parallel), ATM.Alerting.Tests 86 pass, ATM.Health.Tests 79 pass |

## Defects found by actually running the scripts (all fixed in this change)
1. `19_SelfHealing.sql`, `20_VynamicView.sql`, `30_CashAcceptor_DeviceClass.sql` had no `USE [$(DatabaseName)]`: a Create run died with "Invalid object name 'alr.AlertRules'".
2. `21`-`29` used `GRANT/DENY ... ON a, b, c`: T-SQL allows one securable per statement. Split into one statement per object.
3. `21_AssetRepository.sql` filtered indexes used `State NOT IN (...)`, which SQL Server rejects in a filtered-index predicate. Rewritten as `<>` comparisons (same meaning).
4. `11_Alerting.sql` is not re-runnable (plain `CREATE TABLE`), but the manifest and README said it was. Manifest now treats it as first-install; README corrected.
5. `30_*.sql` was missing from `manifest.json`, so `Build-DatabasePackage.ps1` would have refused to build.
6. `atm360_worker` lacked `EXECUTE` on `cfg.fn_GetInt`, which the status projection engine calls: the engine would fail at start. Granted in `16_StatusProjection.sql`.
7. `ops.CommandAudit` hash chain: the row hash covered a 100 ns timestamp but the column and parameter were millisecond / `datetime` precision, so every row failed `VerifyAsync` after a round trip. Fixed in `Audit.cs` and `SqlStores.cs`.
8. `Status.ProjectionEngine` defaults to 0, which lets the ingest path and the projection engine both write status (the dashboard flapped InService / Degraded). The package sets it to 1 (`sql\Enable-StatusProjection.sql`).

New: `db\31_CashAcceptorUnits.sql` (CIM units; see `CASH-CONTRACT.md`).

Run it yourself: `sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i sql\Verify-Database.sql` (add `-C -U` for a SQL login in a lab).
