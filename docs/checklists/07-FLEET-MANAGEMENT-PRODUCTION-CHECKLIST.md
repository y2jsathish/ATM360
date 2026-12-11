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
| [ ] | Bank claim (`atm360_bank`), region and vendor claims issued by the site's identity provider; a user with none sees nothing | Security |
| [ ] | Reconciliation tried against a copy of real `core.ATM` data | Never exercised |

## 18B/18C Inventory and asset API

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Fleet endpoints are not mapped when `FleetManagement:Enabled` is false; only Administrators write; out-of-scope assets read as 404 | `FleetEndpointTests` (written, not yet run) |
| [x] | API refuses moves to Decommissioning, Decommissioned, Disposed and Lost until the approval workflow exists | `FleetEndpointTests` (written, not yet run) |
| [x] | Reconciliation needs all-bank scope | `FleetEndpointTests` (written, not yet run) |
| [x] | Inventory model and `db/22_Inventory.sql` have no field about what a part holds or handles, and grant no DELETE | `InventoryBoundaryTests` (written, not yet run) |
| [x] | Change detection, removal and return, stale-report and missing-value rules | `InventoryTests` (written, not yet run) |
| [ ] | `db/22_Inventory.sql` applied to SQL Server; both views return rows for a linked asset | DBA. Never run |
| [ ] | `SqlAssetStore`, `SqlLocationStore`, `SqlInventoryStore`, `SqlInventorySource` tested against SQL Server (duplicate serial, version conflict, scope filter, batch paging) | No SQL tests exist yet |
| [ ] | Inventory sync run time measured on a copy of a large fleet; content-hash skip added if needed | Never measured |
| [x] | Second-approver workflow for retiring assets | Decommissioning cases (18H). The asset state endpoint still refuses these moves |

## 18D/18E Firmware and configuration

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Firmware:Enabled`; endpoints do not exist otherwise | `FleetFirmwareEndpointTests` (written, not yet run) |
| [x] | A release or baseline is approved by someone other than its creator; the approver comes from the token | `FirmwareTests`, `BaselineTests`, `FleetFirmwareEndpointTests` (written, not yet run) |
| [x] | Revoked release in use is flagged; deprecated and draft releases are never recommended; minimum start version honoured | `FirmwareTests` (written, not yet run) |
| [x] | Model and script have no financial or secret fields and no DELETE grant | `FirmwareBoundaryTests` (written, not yet run) |
| [ ] | `db/23_Firmware_Configuration.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlFirmwareStore` and `SqlBaselineStore` tested against SQL Server | No SQL tests exist yet |
| [ ] | Firmware file store and who may read it decided; `StorageRef` convention agreed | Security and vendor owners |
| [ ] | Decide whether baselines must be per bank | Product |
| [ ] | Advice and drift measured on a large fleet; database-side roll-up if needed | Never measured |

## 18F Certificates

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Certificates:Enabled`; endpoints do not exist otherwise | `FleetCertificateEndpointTests` (written, not yet run) |
| [x] | Register holds public facts only; key material, PEM markers and passwords are refused | `CertificateTests`, `CertificateBoundaryTests` (written, not yet run) |
| [x] | A newer certificate supersedes the older one and completes an open renewal; scope applies to every read and write | `CertificateTests`, `FleetCertificateEndpointTests` (written, not yet run) |
| [x] | Script has no secret or financial columns and no DELETE grant | `CertificateBoundaryTests` (written, not yet run) |
| [ ] | `db/24_Certificates.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlCertificateStore` tested against SQL Server | No SQL tests exist yet |
| [ ] | Decide the feed (CA export or scan) and who runs it | Security and PKI owners |
| [ ] | Decide whether agent mTLS validation should record certificates it sees (not done: auth hot path) | Separate reviewed change |
| [ ] | Reconcile the register's revoked list with the API's configured revocation list | Operations. The register's list is advisory |

## 18G/18H Provisioning and decommissioning

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Provisioning:Enabled`; endpoints do not exist otherwise | `FleetCaseEndpointTests` (written, not yet run) |
| [x] | Approve, complete and dispose need a person other than the opener; the person comes from the token | `CaseTests`, `FleetCaseEndpointTests` (written, not yet run) |
| [x] | Asset state moves still go through `AssetService` (scope, versions, history, dual control) | `CaseTests` (written, not yet run) |
| [x] | Checklists, model and script have no financial or secret words; no DELETE grant; project has no device, agent or gateway reference | `CaseBoundaryTests` (written, not yet run) |
| [ ] | `db/25_Provisioning.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlCaseStore` tested against SQL Server | No SQL tests exist yet |
| [ ] | Decide who may approve (today any Administrator other than the opener) and whether approvers must be in the same bank | Security and operations |
| [ ] | Decide whether checklists must be configurable per bank | Product |
| [ ] | Asset write and case write are two stores and not one transaction; operators know a retry is safe | Operations. Each step accepts an asset already in the target state |

## 18I/18N Release and change management

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Provisioning:Enabled`; endpoints do not exist otherwise | `FleetChangeEndpointTests` (written, not yet run) |
| [x] | A change is decided by someone other than the requester; a release is approved by someone other than its creator; both come from the token | `ChangeReleaseTests`, `FleetChangeEndpointTests` (written, not yet run) |
| [x] | A normal change cannot be approved inside a freeze; an emergency change needs a note and is flagged | `ChangeReleaseTests` (written, not yet run) |
| [x] | A ring starts only in order, after the soak time, inside the change's window, with the change still approved and no freeze | `ChangeReleaseTests` (written, not yet run) |
| [x] | Release items point at approved firmware or baselines only | `ChangeReleaseTests` with a test verifier. `CatalogueItemVerifier` is untested |
| [x] | Script has no secret or financial columns and no DELETE grant | `CaseBoundaryTests` (written, not yet run) |
| [ ] | `db/26_Release_Change.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlChangeStore` and `SqlReleaseStore` tested against SQL Server | No SQL tests exist yet |
| [ ] | Decide how a ring is actually carried out (Remote Operations command, vendor tool) and who records it | Operations. The platform tracks the plan only |
| [ ] | Decide whether freeze windows should also apply to Remote Operations commands (not done: Phase 17 is unchanged) | Separate reviewed change |
| [ ] | Decide whether emergency changes need a named second approver role | Security and change board |

## 18J/18M Compliance and vendor management

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Compliance:Enabled`; endpoints do not exist otherwise | `FleetComplianceEndpointTests` (written, not yet run) |
| [x] | Compliance reads fleet records only; the project has no device, agent, gateway or Remote Operations reference | `ComplianceBoundaryTests` (written, not yet run) |
| [x] | A control whose module is off is "not assessed", never counted as passed | `EngineTests`, `ServiceTests` (written, not yet run) |
| [x] | An exception is approved by someone other than the requester, expires, and can be revoked; a waived finding stays visible on the asset | `ServiceTests`, `FleetComplianceEndpointTests` (written, not yet run) |
| [x] | Vendor profiles and model dates need an all-bank scope; contracts follow bank scope | `VendorTests`, `FleetComplianceEndpointTests` (written, not yet run) |
| [x] | Script has no secret or financial columns and no DELETE grant | `ComplianceBoundaryTests` (written, not yet run) |
| [ ] | `db/27_Compliance_Vendors.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlComplianceStore`, `SqlVendorStore` and `ComplianceSnapshotJob` tested against SQL Server | No SQL tests exist yet |
| [ ] | Map the controls and severities to the bank's own policy; add controls where needed | Compliance and security owners |
| [ ] | Decide who may approve exceptions and the longest exception (`MaxExceptionDays`) | Compliance owner |
| [ ] | Time a report on the real fleet size and tune `MaxAssets` | Operations |
| [ ] | Fill in vendor contacts and model end-of-support dates for the models in use | Vendor manager |

## 18K/18L Fleet health and capacity planning

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Capacity:Enabled`; endpoints do not exist otherwise | `FleetCapacityEndpointTests` (written, not yet run) |
| [x] | Live status is read from `core.ATM` and never recomputed; the project has no device, agent, gateway or Remote Operations reference | `CapacityBoundaryTests` (written, not yet run) |
| [x] | Missing status, unknown status and unlinked assets are counted apart and left out of availability | `HealthTests` (written, not yet run) |
| [x] | Health and plans respect bank, region and vendor scope | `CapacityTests`, `FleetCapacityEndpointTests` (written, not yet run) |
| [x] | Refresh forecast uses the earlier of age and vendor end-of-support and shows the gap to the plan | `CapacityTests` (written, not yet run) |
| [x] | Script has no secret or financial columns and no DELETE grant | `CapacityBoundaryTests` (written, not yet run) |
| [ ] | `db/28_FleetHealth_Capacity.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlFleetStatusSource`, `SqlCapacityStore` and `HealthSnapshotJob` tested against SQL Server | No SQL tests exist yet |
| [ ] | Time a health report and a forecast at the real fleet size and tune `MaxAssets` | Operations |
| [ ] | Agree the refresh age and fill in commissioning dates and vendor end-of-support dates | Asset and vendor managers |
| [ ] | Decide whether growth should use the asset state history for removals (today: last change date) | Product |


## 18O Enterprise reporting and dashboard screens

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Off unless `FleetManagement:Reporting:Enabled`; endpoints do not exist otherwise | `FleetReportEndpointTests` (written, not yet run) |
| [x] | Reports read only through the fleet services, so bank, region and vendor scope applies | `ReportTests` (written, not yet run) |
| [x] | A schedule can never read more than its creator could | `ReportTests` (written, not yet run) |
| [x] | CSV cells that start like a formula are defused | `RendererTests` (written, not yet run) |
| [x] | Project has no device, agent or Remote Operations reference; script has no secret or financial columns and no DELETE grant | `ReportBoundaryTests` (written, not yet run) |
| [x] | Dashboard pages appear only when the server offers them and the role allows | `FleetPageTests` (written, not yet run) |
| [ ] | `db/29_FleetReporting.sql` applied to SQL Server | DBA. Never run |
| [ ] | `SqlReportStore` and `ReportSchedulerJob` tested against SQL Server | No SQL tests exist yet |
| [ ] | XAML views opened on Windows and checked with a screen reader | UI owner. Never opened |
| [ ] | Time the largest report at the real fleet size and tune `MaxRows` and `MaxOutputChars` | Operations |
| [ ] | Decide how long scheduled output is kept and who may fetch it | Security and compliance owners |

## Phase 18 sign-off

| Done | Item | Owner |
|---|---|---|
| [ ] | Solution builds and every test project passes on a machine with the .NET SDK | Engineering. Nothing in Phase 18 has been compiled |
| [ ] | Scripts 21 to 29 applied in order on a copy of production, then re-applied to prove they are re-runnable | DBA |
| [ ] | Phase 17 prohibition and command allow-list tests still pass unchanged | Engineering |
| [ ] | Penetration test of the fleet endpoints, including cross-bank access | Security |
| [ ] | Load test at 100,000 assets | Operations |
| [ ] | Security, operations and compliance sign-off against the three Phase 18 guides | Bank |
