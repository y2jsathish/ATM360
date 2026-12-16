# ATM360 server readiness report (S1) - DN200V lab

Audited from the repository, not from its documents. Every line below says what was run. Run environment: Linux container, .NET SDK 10.0.116, SQL Server 2022 (16.0.4335) in Docker. **Windows Server, IIS/Windows services, the WPF dashboard and the real ATM were not available**; those parts are marked "not executed".

## Components found

| Component | Where | Found | Evidence |
|---|---|---|---|
| Agent ingest site (mTLS) and user site (JWT, API, hub, alert engine, health scoring, status projection engine) | `src/Server/ATM360.Api` (one binary, two sites) | Yes | Built; both sites started; `/health/ready` 200 on both |
| Database scripts | `db/00..31`, `99`; `deploy/database` | Yes | Deployed with the real `Deploy-Database.ps1` (Create, Upgrade, re-runs); smoke 13 of 13 |
| Agent transport contract | `ATM.Api.Contracts`; `/ingest/events`, `/heartbeat`, `/host`, `/cash` | Yes | Exercised by replay with a DEV certificate |
| Dashboard | `src/Dashboard/ATM360.Dashboard` (WPF) and SignalR hub `/hubs/dashboard` | Yes | WPF builds and its unit tests pass; WPF not launched; hub verified with a SignalR probe |
| CIM cash-unit ingest | **Missing** | Added (`db/31`, `/ingest/cash-units`, `GET /atms/{id}/cash-units`) | 8 new tests; e2e E70 to E72 |
| Windows-service hosting of the API | Missing | Added (`UseWindowsService`) | Builds; not run on Windows |
| DEV server package, installer, verifier, rollback | `deploy/server-dev` | Added | Package built; installer `-DryRun` and rollback `-DryRun` run on Linux; the real install not run |

## Defects found and fixed

1. `db/19`, `db/20`, `db/30` had no `USE` header and ran in `master` or failed under `sqlcmd -b`. Fixed.
2. `db/21..29` used one `GRANT/DENY` with several objects, which SQL Server rejects. Split to one statement per object.
3. `db/21` filtered indexes used `NOT IN`, which is not allowed in a filter. Rewritten as `<>` conjunctions.
4. `11_Alerting.sql` was listed as re-runnable but is not. Manifest now marks it first install; `db/30` and `db/31` added.
5. `cfg.fn_GetInt` had no `EXECUTE` for the worker role, so the user-site engine failed. Grant added in `db/16`.
6. Audit hash chain broke because the hash covered 100 ns ticks while storage is `datetime2(3)`. Fixed in `Audit.cs` and `SqlStores.cs`.
7. With `Status.ProjectionEngine = 0` the ingest path and the projection engine both write status and it flaps. `sql/Enable-StatusProjection.sql` sets 1; installer runs it; verify checks it.
8. OpenAPI snapshot regenerated for the new endpoints.

## Not changed

No .NET version change (net10.0 kept). No change to agent contracts, ingest dedupe key, projection rules or roles. New contracts are additive.

## Readiness verdict

Server components are ready for a first DEV replay on Windows Server + SQL Server **after** the installer is run once on that host. See `KNOWN-LIMITATIONS.md` for what was not executed.

## Test evidence (Linux, SQL Server 2022 container)

`dotnet test ATM360.sln -c Release`: 30 of 31 test projects passed with 0 failures (2,047 tests). `ATM.Api.Tests`, run on its own against the SQL database: 313 passed, 4 skipped, 0 failed. When the SQL-backed suites run in parallel against one database, `ATM.Api.Tests` showed 3 failures (alert engine and presence tests that share state); they passed 6 of 6 times alone and in the full single run. Run the SQL-backed suites one at a time.
Package end-to-end replay on a fresh database: 32 of 32 checks passed (`tests/e2e/Invoke-DN200VEndToEnd.ps1`, DEV certificates, synthetic CIM fixture). The first InService took 77 s because a registered but never-seen ATM carries an open AtmOffline alert until the first heartbeat plus the resolve hold.
