# Fleet management production checklist (Phase 18)

**[x]** verified in this repository by a test or file. **[ ]** open: needs a lab, customer system or decision. Nothing marked open has been done. This list grows with each Phase 18 pull request.

## 18A Asset repository

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Fleet is off by default (`FleetManagement:Enabled`) | `ServiceTests.Disabled_by_default_refuses_registration` (written, not yet run) |
| [x] | Lifecycle move table in code equals the one in `fleet.usp_ChangeAssetState` | `LifecycleTests.Move_table_matches_the_stored_procedure` (written, not yet run) |
| [x] | Fleet projects cannot reference XFS, device, agent, gateway or signing projects; asset model and script have no financial field | `FleetBoundaryTests` (written, not yet run) |
| [x] | Retire, dispose and lose need a different approver and a reason | `ServiceTests` (written, not yet run) |
| [ ] | The solution builds and all Phase 18 tests pass in CI | First CI run on the pull request. No .NET SDK was available when this was written |
| [ ] | `db/21_AssetRepository.sql` applied to a real SQL Server 2022, run twice (re-runnable), `usp_ChangeAssetState` exercised | DBA. Never run |
| [ ] | Bank, region and vendor scope mapped to the site's identity provider groups | Security. Arrives with the REST endpoints |
| [ ] | SQL Server store, REST endpoints and `FleetAdministrator` policy | Next pull request |
| [ ] | Reconciliation tried against a copy of real `core.ATM` data | Never exercised |
