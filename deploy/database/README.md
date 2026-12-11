# ATM360 database deployment package (Phase 19)

Wraps the existing scripts in `db/` and `deploy/sql/`. It adds no schema and changes no script. Design: `docs/deployment/DEPLOYMENT-ARCHITECTURE.md`, section "Database".

| File | Purpose |
|---|---|
| `manifest.json` | Order and mode (FirstInstall, Rerunnable, DevOnly, Validate) of every script. The build fails if `db/` and the manifest disagree. |
| `Build-DatabasePackage.ps1` | Builds `out/ATM360-database-<version>/` and a `.zip` with `SHA256SUMS.txt`. Leaves out the sample data unless `-IncludeDevSeed`. |
| `Deploy-Database.ps1` | `-Mode Create` (00-09, 11-29, 99, logins, verify) or `-Mode Upgrade` (backup, 11-29, 99, verify). `-DryRun` prints every command. |
| `Validate-Database.ps1` | Read-only: `99_Validate.sql` and `Verify-Deployment.sql`. |
| `Rollback-Database.ps1` | Restores the pre-upgrade backup. Destructive; needs `-ConfirmDatabaseName`. |
| `sql/Backup-Database.sql`, `sql/Restore-Database.sql` | Copy-only checksummed backup and the restore. |
| `tests/Test-DatabasePackage.ps1` | Offline tests (no SQL Server): script order, environment rules, package contents. |

## Create, upgrade, rollback in one place

```powershell
# build (any machine with PowerShell)
.\Build-DatabasePackage.ps1 -Version 1.0.0

# new database
.\Deploy-Database.ps1 -Mode Create -Environment Lab -Server SQLLAB01 -DataPath 'D:\SQLData\' -LogPath 'L:\SQLLogs\' `
    -AgentSiteLogin 'CORP\svc-atm360-agent$' -UserSiteLogin 'CORP\svc-atm360-user$' -WorkerLogin 'CORP\svc-atm360-user$'

# upgrade
.\Deploy-Database.ps1 -Mode Upgrade -Environment Production -Server SQLPRD01 -BackupFile 'D:\Backup\ATM360-pre-1.1.0.bak'

# roll back a failed upgrade (stop all ATM360 sites first)
.\Rollback-Database.ps1 -Server SQLPRD01 -BackupFile 'D:\Backup\ATM360-pre-1.1.0.bak' -ConfirmDatabaseName ATM360
```

Always run with `-DryRun` first. Authentication is Windows integrated; `-SqlUser` reads the password from the `ATM360_SQL_PASSWORD` environment variable.

## Rules the scripts enforce

- The sample data (`10_Sample_Data_DEV_ONLY.sql`) is allowed in **Dev only**.
- An upgrade needs a backup path. `-SkipBackup` is refused in UAT and Production.
- Scripts 00-09 run only in Create. Upgrade runs 11-29, which are re-runnable by design.
- `00_Create_Database.sql` is not changed: it pre-allocates about 46 GB of data and a 4 GB log. Small machines (Dev) get a smaller variant in the developer package (a later Phase 19 PR).

## Not verified

These scripts were written and tested without SQL Server and without `sqlcmd`. The offline tests prove ordering, guards and package contents only. Nothing here has created, upgraded or restored a real database. Rehearse Create, Upgrade and Rollback on a throw-away SQL Server 2022 before UAT.
