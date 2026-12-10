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
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 99_Validate.sql
```

Development and test only:

```
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i 10_Sample_Data_DEV_ONLY.sql
sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i tests/Smoke_Tests.sql
```

Scripts are not re-runnable against an existing database (they create objects). Use a fresh database or drop and recreate in non-production.
Application connections must keep the default `QUOTED_IDENTIFIER ON` (all .NET drivers do).
