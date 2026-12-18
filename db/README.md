# ATM360 database scripts (Phase 3)

Target: SQL Server 2022. Design rationale: `docs/architecture/PHASE-3-DATABASE-DESIGN.md`.

## Deploy (new database)

Run with `sqlcmd -b -I` (`-I` sets QUOTED_IDENTIFIER ON, required by the filtered and computed-column indexes). Variables have no defaults; pass them with `-v`.

```
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 DataPath="D:\SQLData\" LogPath="L:\SQLLogs\" -i 00_Create_Database.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 01_Schemas_and_Reference.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 02_Partitioning.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 03_Core_Tables.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 04_Events_Alerts_Config_Audit.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 05_Indexes.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 06_Procedures_Functions_Views.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 07_Security.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 08_Seed_Reference_Data.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 09_Agent_Jobs.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 11_Alerting.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 12_HealthScoring.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 13_HostOperations.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 14_Analytics.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 15_StatusDerivation.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 16_StatusProjection.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 17_LivePresence.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 18_RemoteOperations.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 19_SelfHealing.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 20_VynamicView.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 21_AssetRepository.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 22_Inventory.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 23_Firmware_Configuration.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 24_Certificates.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 25_Provisioning.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 26_Release_Change.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 27_Compliance_Vendors.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 28_FleetHealth_Capacity.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 29_FleetReporting.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 30_CashAcceptor_DeviceClass.sql   # existing databases only: adds ref.DeviceClass 8 (new installs already have it)
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 32_RemoteOps_EJ.sql   # Phase 20: file transfer, execution steps, EJ metadata. Rollback: Rollback_32_RemoteOps_EJ.sql. Not yet run on a SQL Server
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 33_AlertWorkflow.sql   # G-05: alert assignment (alr.Alerts.AssignedTo/AssignedUtc) and alr.AlertComments. Rollback: Rollback_33_AlertWorkflow.sql. Not yet run on a SQL Server
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 34_CashProvenance.sql   # G-08: cash provenance (Source column on three cash tables, optional @Source on the two cash procedures). Rollback: Rollback_34_CashProvenance.sql. Not yet run on a SQL Server
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 35_EjBatch.sql   # Phase 20: ej.Batch, one row per stored EJ streaming batch. Rollback: Rollback_35_EjBatch.sql. Not yet run on a SQL Server
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 99_Validate.sql
```

Development and test only:

```
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 10_Sample_Data_DEV_ONLY.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i tests/Smoke_Tests.sql
```

Scripts 00 to 09 are first-install only (they create objects). Script 11 is first-install only (it creates tables with no existence guard). Scripts 12 to 30 and 99 are safe to re-run (verified against SQL Server 2022), so an upgrade is "re-run 12 to 30, then 99".

`00_Create_Database.sql` pre-allocates about 46 GB of data files and a 4 GB log, and the file names are fixed, so a second ATM360 database on the same server needs the names edited. Edit sizes and paths before running it.

After the scripts, use `deploy/sql` for logins and roles (`Create-DatabaseUsers.sql`), ATM registration (`Register-Atms.sql`) and checks (`Verify-Deployment.sql`). See `docs/architecture/PHASE-15-DEPLOYMENT-GUIDE.md`.
Application connections must keep the default `QUOTED_IDENTIFIER ON` (all .NET drivers do).
