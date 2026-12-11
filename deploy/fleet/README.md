# Fleet management deployment (Phase 18)

Everything is off until you turn it on. Order:

1. Apply `db/21_AssetRepository.sql`, `db/22_Inventory.sql`, `db/23_Firmware_Configuration.sql`, `db/24_Certificates.sql`, `db/25_Provisioning.sql`, `db/26_Release_Change.sql`, `db/27_Compliance_Vendors.sql`, `db/28_FleetHealth_Capacity.sql`, then `db/29_FleetReporting.sql` (after scripts 1 to 20). All are re-runnable.
2. Merge `appsettings.Fleet.example.json` into the API host settings. Set `FleetManagement:Enabled` to `true`. Set `FleetManagement:Inventory:Enabled` to `true` only when you want the sync job (it reads `core.ATMDevice` and `core.HostTelemetry`; it contacts no terminal).
3. Give users a bank claim (`atm360_bank`, one value per bank) next to their existing region or vendor claims, or the all-scope claim. A user with neither sees nothing. Writes need the Administrator role.
   Set `FleetManagement:Firmware:Enabled` to `true` for the firmware catalogue, firmware advice, baselines and drift. It needs inventory data to say anything useful.
   Set `FleetManagement:Certificates:Enabled` to `true` for the certificate register, expiry report and renewal tracking. Something has to feed it: record certificates with `POST /api/v1/fleet/certificates` from a CA export or scan. It never reads a certificate from a terminal.
   Set `FleetManagement:Compliance:Enabled` to `true` for compliance controls, exceptions, snapshots and vendor management. It works best with inventory, firmware and certificates enabled: a control whose module is off is shown as not assessed. Set `SnapshotInterval` (for example `1.00:00:00`) to save a snapshot per bank on a schedule. It reads fleet records only and never contacts a terminal.
   Set `FleetManagement:Capacity:Enabled` to `true` for fleet health roll-ups and capacity planning. Health reads the status the Status Projection already stores in `core.ATM`, so the Status Projection must be running. Set `SnapshotInterval` to save a health snapshot per bank on a schedule. It never contacts a terminal.
   Set `FleetManagement:Reporting:Enabled` to `true` for the report catalogue, CSV and JSON export, and scheduled reports. Reports read through the other fleet modules, so a report from a module that is off is not offered. `SchedulerInterval` (for example `00:05:00`) turns on scheduled runs. Output is kept in the database and fetched through the API: nothing is emailed or sent anywhere.
   Set `FleetManagement:Provisioning:Enabled` to `true` for provisioning and decommissioning cases. The same switch turns on change requests, freeze windows and release plans. Give the people who approve and complete cases, changes and releases their own Administrator logins: the API takes the approver from the token and refuses the person who opened the case.
4. Define banks, regions and sites (`POST /api/v1/fleet/banks`, `/banks/{bank}/regions`, `/banks/{bank}/sites`), then register assets.
5. Run `GET /api/v1/fleet/reconciliation` (all-bank scope) to see which monitored terminals have no asset and what does not match. `POST /api/v1/fleet/reconciliation/apply` links only exact, unambiguous matches.

Not verified: none of this has been run against SQL Server, a real identity provider or real terminals.
