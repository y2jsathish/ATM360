# Fleet management deployment (Phase 18)

Everything is off until you turn it on. Order:

1. Apply `db/21_AssetRepository.sql`, then `db/22_Inventory.sql` (after scripts 1 to 20). Both are re-runnable.
2. Merge `appsettings.Fleet.example.json` into the API host settings. Set `FleetManagement:Enabled` to `true`. Set `FleetManagement:Inventory:Enabled` to `true` only when you want the sync job (it reads `core.ATMDevice` and `core.HostTelemetry`; it contacts no terminal).
3. Give users a bank claim (`atm360_bank`, one value per bank) next to their existing region or vendor claims, or the all-scope claim. A user with neither sees nothing. Writes need the Administrator role.
4. Define banks, regions and sites (`POST /api/v1/fleet/banks`, `/banks/{bank}/regions`, `/banks/{bank}/sites`), then register assets.
5. Run `GET /api/v1/fleet/reconciliation` (all-bank scope) to see which monitored terminals have no asset and what does not match. `POST /api/v1/fleet/reconciliation/apply` links only exact, unambiguous matches.

Not verified: none of this has been run against SQL Server, a real identity provider or real terminals.
