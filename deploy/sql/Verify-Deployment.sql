/*==============================================================================
 ATM360 | Phase 15 | Verify-Deployment.sql
 Read-only checks of a deployed ATM360 database. One row per check: PASS, WARN
 or FAIL, with the evidence. Run after deployment and again after each upgrade.
 Needs a login that can read sys.* and msdb (WARN, not FAIL, when msdb is not readable).
 Variable: DatabaseName
 FAIL means the platform will not work; WARN means it works but something a person should look at.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
USE [$(DatabaseName)];
GO
DECLARE @r TABLE (Ord INT IDENTITY(1,1), Area VARCHAR(20), Check_ NVARCHAR(120), Status VARCHAR(4), Detail NVARCHAR(400));
DECLARE @n INT, @s NVARCHAR(400);

-- schema and scripts
SELECT @n = COUNT(*) FROM sys.database_principals WHERE name IN (N'atm360_ingest', N'atm360_api', N'atm360_worker', N'atm360_auditor', N'atm360_dba_ops') AND type = 'R';
INSERT @r VALUES ('Database', N'The five ATM360 roles exist (db/07)', IIF(@n = 5, 'PASS', 'FAIL'), CONCAT(@n, N' of 5'));
SELECT @n = COUNT(*) FROM sys.objects WHERE name IN (N'usp_UpsertHeartbeat', N'usp_UpsertHostTelemetry', N'usp_ReportCashLevels', N'usp_AppendAuditLog') AND type = 'P';
INSERT @r VALUES ('Database', N'Ingest procedures exist (db/06, 13, 14)', IIF(@n = 4, 'PASS', 'FAIL'), CONCAT(@n, N' of 4. 13_HostOperations.sql and 14_Analytics.sql are needed for host and cash data.'));
SELECT @n = COUNT(*) FROM sys.objects WHERE name IN (N'usp_RefreshAtmStatus', N'usp_ApplyAtmReportedState', N'usp_ApplyDeviceStatus') AND type = 'P';
INSERT @r VALUES ('Database', N'Status derivation procedures exist (db/15)', IIF(@n = 3, 'PASS', 'FAIL'), CONCAT(@n, N' of 3. Without 15_StatusDerivation.sql every ATM stays Unknown.'));
SELECT @n = COUNT(*) FROM alr.AlertRules WHERE Enabled = 1;
INSERT @r VALUES ('Database', N'Alert rules are loaded and enabled (db/11, 13)', IIF(@n >= 24, 'PASS', IIF(@n > 0, 'WARN', 'FAIL')), CONCAT(@n, N' enabled rules; a full install has at least 24'));
SELECT @n = COUNT(*) FROM core.ATMVendor WHERE IsActive = 1;
INSERT @r VALUES ('Database', N'Vendor rows are present (db/08)', IIF(@n >= 5, 'PASS', 'FAIL'), CONCAT(@n, N' active vendors'));
SELECT @n = COUNT(*) FROM sys.partition_functions f JOIN sys.partition_range_values v ON v.function_id = f.function_id WHERE f.name = N'pf_MonthlyUtc' AND CONVERT(DATETIME2(3), v.value) > DATEADD(MONTH, 1, SYSUTCDATETIME());
INSERT @r VALUES ('Database', N'Monthly partitions exist for at least two more months', IIF(@n >= 2, 'PASS', 'FAIL'), CONCAT(@n, N' future boundaries; the nightly "Ensure partitions" job keeps this ahead. Inserts fail without a partition.'));
SELECT @n = COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1;
INSERT @r VALUES ('Database', N'No untrusted or disabled foreign keys', IIF(@n = 0, 'PASS', 'WARN'), CONCAT(@n, N' found; run db/99_Validate.sql for the list'));

-- security
SELECT @n = COUNT(*) FROM sys.database_role_members i JOIN sys.database_principals ri ON ri.principal_id = i.role_principal_id AND ri.name = N'atm360_ingest'
JOIN sys.database_role_members o ON o.member_principal_id = i.member_principal_id JOIN sys.database_principals ro ON ro.principal_id = o.role_principal_id AND ro.name IN (N'atm360_api', N'atm360_worker');
INSERT @r VALUES ('Security', N'The agent site login holds no api or worker rights', IIF(@n = 0, 'PASS', 'FAIL'), CONCAT(@n, N' overlapping memberships. The internet-facing agent site must not be able to touch alerts.'));
SELECT @n = COUNT(*) FROM sys.database_role_members a JOIN sys.database_principals ra ON ra.principal_id = a.role_principal_id AND ra.name = N'atm360_api'
JOIN sys.database_role_members w ON w.member_principal_id = a.member_principal_id JOIN sys.database_principals rw ON rw.principal_id = w.role_principal_id AND rw.name = N'atm360_worker';
INSERT @r VALUES ('Security', N'The user site login is separate from the worker login', IIF(@n = 0, 'PASS', 'WARN'), CONCAT(@n, N' login(s) hold both atm360_api and atm360_worker. Acceptable for a site with one Windows identity; a separate worker login is stricter.'));
SELECT @n = COUNT(*) FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id AND r.name = N'atm360_ingest';
INSERT @r VALUES ('Security', N'The agent site login is in atm360_ingest', IIF(@n >= 1, 'PASS', 'FAIL'), CONCAT(@n, N' member(s)'));
SELECT @n = COUNT(*) FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id AND r.name = N'atm360_api';
INSERT @r VALUES ('Security', N'The user site login is in atm360_api', IIF(@n >= 1, 'PASS', 'FAIL'), CONCAT(@n, N' member(s)'));
SELECT @n = COUNT(*) FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id AND r.name = N'atm360_worker';
INSERT @r VALUES ('Security', N'A worker login is in atm360_worker (alert engine, health scoring)', IIF(@n >= 1, 'PASS', 'WARN'), CONCAT(@n, N' member(s). Without one the alert engine and health scoring cannot run.'));
SELECT @n = COUNT(*) FROM sys.database_principals p JOIN sys.database_role_members rm ON rm.member_principal_id = p.principal_id JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
WHERE r.name IN (N'db_owner', N'db_datareader', N'db_datawriter', N'db_ddladmin') AND p.name IN (SELECT m.name FROM sys.database_role_members x JOIN sys.database_principals m ON m.principal_id = x.member_principal_id JOIN sys.database_principals rr ON rr.principal_id = x.role_principal_id WHERE rr.name LIKE N'atm360[_]%');
INSERT @r VALUES ('Security', N'No ATM360 login also has a broad fixed role', IIF(@n = 0, 'PASS', 'FAIL'), CONCAT(@n, N' memberships of db_owner, db_datareader, db_datawriter or db_ddladmin'));
SELECT @n = COUNT(*) FROM sys.database_permissions pr JOIN sys.database_principals p ON p.principal_id = pr.grantee_principal_id AND p.name = N'atm360_ingest' WHERE pr.state IN ('G', 'W') AND pr.permission_name = 'SELECT' AND pr.major_id IN (OBJECT_ID('alr.Alerts'), OBJECT_ID('evt.HardwareEvents'));
INSERT @r VALUES ('Security', N'The ingest role cannot read alerts or stored events', IIF(@n = 0, 'PASS', 'FAIL'), CONCAT(@n, N' such grants'));
SELECT @n = COUNT(*) FROM sys.database_principals WHERE name = N'guest' AND type = 'S' AND EXISTS (SELECT 1 FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID('guest') AND permission_name = 'CONNECT' AND state IN ('G', 'W'));
INSERT @r VALUES ('Security', N'The guest user cannot connect', IIF(@n = 0, 'PASS', 'WARN'), IIF(@n = 0, N'guest is disabled', N'guest has CONNECT; revoke it'));

-- jobs (msdb)
BEGIN TRY
    SELECT @n = COUNT(*) FROM msdb.dbo.sysjobs WHERE name LIKE N'ATM360 -%' AND enabled = 1;
    INSERT @r VALUES ('Jobs', N'The four maintenance jobs exist and are enabled (db/09)', IIF(@n >= 4, 'PASS', IIF(CAST(SERVERPROPERTY('EngineEdition') AS int) = 4, 'WARN', 'FAIL')), CONCAT(@n, N' of 4. Without them partitions run out and retention never runs.', IIF(CAST(SERVERPROPERTY('EngineEdition') AS int) = 4 AND @n < 4, N' SQL Server Express has no SQL Agent: run the maintenance procedures by hand or from Task Scheduler.', N'')));
    SELECT @n = COUNT(*) FROM msdb.dbo.sysjobs j JOIN msdb.dbo.sysjobhistory h ON h.job_id = j.job_id AND h.step_id = 0 AND h.run_status = 0 AND h.run_date >= CONVERT(INT, FORMAT(DATEADD(DAY, -7, GETDATE()), 'yyyyMMdd')) WHERE j.name LIKE N'ATM360 -%';
    INSERT @r VALUES ('Jobs', N'No maintenance job failed in the last 7 days', IIF(@n = 0, 'PASS', 'FAIL'), CONCAT(@n, N' failed run(s)'));
END TRY
BEGIN CATCH
    INSERT @r VALUES ('Jobs', N'Maintenance jobs', 'WARN', N'msdb could not be read with this login; check the SQL Server Agent jobs by hand.');
END CATCH;

-- fleet
SELECT @n = COUNT(*) FROM core.ATM WHERE IsActive = 1;
INSERT @r VALUES ('Fleet', N'ATMs are registered (deploy/sql/Register-Atms.sql)', IIF(@n > 0, 'PASS', 'WARN'), CONCAT(@n, N' active ATMs'));
SELECT @n = COUNT(*) FROM core.ATM a WHERE a.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM core.ATMDevice d WHERE d.AtmId = a.AtmId AND d.IsActive = 1);
INSERT @r VALUES ('Fleet', N'Every ATM has at least one device', IIF(@n = 0, 'PASS', 'WARN'), CONCAT(@n, N' ATMs without devices; their device events would be quarantined'));
SELECT @n = COUNT(*) FROM core.ATM a WHERE a.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM core.Heartbeat h WHERE h.AtmId = a.AtmId);
INSERT @r VALUES ('Fleet', N'ATMs that have never sent a heartbeat', IIF(@n = 0, 'PASS', 'WARN'), CONCAT(@n, N' (expected during a rollout; the agent is not installed, not enabled, or refused)'));
SELECT @n = COUNT(*) FROM core.Heartbeat h JOIN core.ATM a ON a.AtmId = h.AtmId AND a.IsActive = 1 WHERE h.LastSeenUtc >= DATEADD(SECOND, -120, SYSUTCDATETIME());
INSERT @r VALUES ('Fleet', N'ATMs with a heartbeat in the last 2 minutes', IIF(@n > 0, 'PASS', 'WARN'), CONCAT(@n, N' ATMs'));
SELECT @n = COUNT(*) FROM core.HostTelemetry WHERE ReceivedUtc >= DATEADD(MINUTE, -30, SYSUTCDATETIME());
INSERT @r VALUES ('Fleet', N'ATMs reporting host data in the last 30 minutes (HostMonitor)', IIF(@n > 0, 'PASS', 'WARN'), CONCAT(@n, N' ATMs; WARN is normal if HostMonitor is not enabled'));
SELECT @n = COUNT(*) FROM core.CashCassette WHERE ObservedUtc >= DATEADD(MINUTE, -30, SYSUTCDATETIME());
INSERT @r VALUES ('Fleet', N'Cash units reported in the last 30 minutes', IIF(@n > 0, 'PASS', 'WARN'), CONCAT(@n, N' cassettes; forecasts need this and two weeks of history'));
SELECT @n = COUNT(*) FROM evt.QuarantinedEvents WHERE ReceivedUtc >= DATEADD(DAY, -1, SYSUTCDATETIME());
INSERT @r VALUES ('Fleet', N'Events quarantined in the last 24 hours', IIF(@n = 0, 'PASS', 'WARN'), CONCAT(@n, N' (an unknown device or a malformed event; look at ReasonCode in evt.QuarantinedEvents)'));
SELECT @n = COUNT(*) FROM core.ATMHealth WHERE CalculatedUtc >= DATEADD(MINUTE, -5, SYSUTCDATETIME());
INSERT @r VALUES ('Fleet', N'Health scores calculated in the last 5 minutes', IIF(@n > 0, 'PASS', 'WARN'), CONCAT(@n, N' ATMs; WARN means HealthScoring is not enabled or its leader is down'));
SELECT @n = COUNT(*) FROM core.ATM a JOIN core.Heartbeat h ON h.AtmId = a.AtmId
WHERE a.IsActive = 1 AND h.LastSeenUtc >= DATEADD(MINUTE, -2, SYSUTCDATETIME()) AND a.Connectivity = 0;
INSERT @r VALUES ('Fleet', N'ATMs with a fresh heartbeat but Connectivity still Unknown', IIF(@n = 0, 'PASS', 'WARN'), IIF(@n = 0, N'none', CONCAT(@n, N' ATMs. The status derivation sweep is not running: enable StatusDerivation on the user site (it needs ConnectionStrings:Worker).')));
SELECT @n = COUNT(*) FROM sys.objects WHERE name IN (N'usp_ApplyAtmStatusBatch', N'usp_PurgeAtmStatusHistory') AND type = 'P';
INSERT @r VALUES ('Database', N'Status projection procedures exist (db/16)', IIF(@n = 2, 'PASS', 'WARN'), CONCAT(@n, N' of 2. Needed only when the status projection engine is used instead of the Phase 16 sweep.'));
SELECT @n = COALESCE(TRY_CONVERT(INT, ConfigValue), 0) FROM cfg.Configuration WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine';
INSERT @r VALUES ('Fleet', N'Status writer setting (cfg Status.ProjectionEngine)', 'PASS', IIF(@n = 1, N'1: the status projection engine owns status. StatusDerivation must be off.', N'0: the Phase 16 sweep owns status. StatusProjection must be off.'));
SELECT @n = COUNT(*) FROM core.ATM WHERE IsActive = 1 AND ReportedOperational IS NULL AND Connectivity = 1;
INSERT @r VALUES ('Fleet', N'Connected ATMs that have not yet reported an operational state', IIF(@n = 0, 'PASS', 'WARN'), IIF(@n = 0, N'none', CONCAT(@n, N' ATMs. Normal right after an agent installs, until it sends its first AtmStateChanged. If it persists, check that the agent has monitored devices configured and that their device names match core.ATMDevice.')));
SELECT @n = COUNT(*) FROM sys.objects WHERE name IN (N'DashboardSession', N'usp_ReportLiveSessions');
INSERT @r VALUES ('Database', N'Live presence objects exist (db/17)', IIF(@n = 2, 'PASS', 'WARN'), CONCAT(@n, N' of 2. Needed by the dashboard hub presence reporter.'));
SELECT @n = COUNT(*) FROM core.DashboardSession WHERE LastSeenUtc >= DATEADD(MINUTE, -2, SYSUTCDATETIME());
INSERT @r VALUES ('Fleet', N'Dashboard sessions reported in the last 2 minutes', 'PASS', CONCAT(@n, N' connections. 0 is normal when no operator is signed in.'));

SELECT Area, Check_ AS [Check], Status, Detail FROM @r ORDER BY Ord;
IF EXISTS (SELECT 1 FROM @r WHERE Status = 'FAIL') RAISERROR('At least one check FAILED.', 11, 1);
GO
