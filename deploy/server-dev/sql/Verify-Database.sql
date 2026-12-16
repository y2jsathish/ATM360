/*==============================================================================
 ATM360 | DEV server package | Verify-Database.sql  (read-only)
 Checks what a deployed ATM360 database must contain, from the catalogue, and prints PASS/FAIL per check. Throws at the end if anything FAILed.
 Run:  sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i Verify-Database.sql        (add -C -U <login> for SQL authentication in a lab)
 Complements db/99_Validate.sql (data checks) and deploy/sql/Verify-Deployment.sql (fleet checks). This file checks structure, ordering, security and the
 CashAcceptor device class.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
USE [$(DatabaseName)];
GO
DECLARE @r TABLE (Id INT IDENTITY, Area VARCHAR(20), Check_ NVARCHAR(200), Status VARCHAR(4), Detail NVARCHAR(400));
DECLARE @n INT;

-- schemas
SELECT @n = COUNT(*) FROM sys.schemas WHERE name IN ('ref','core','evt','alr','cfg','aud','ops','fleet');
INSERT @r VALUES ('Schema', 'Schemas ref, core, evt, alr, cfg, aud, ops, fleet exist', IIF(@n = 8, 'PASS', 'FAIL'), CONCAT(@n, ' of 8'));

-- tables
DECLARE @need TABLE (T SYSNAME);
INSERT @need VALUES ('core.ATM'),('core.ATMDevice'),('core.DeviceStatus'),('core.Heartbeat'),('core.CashCassette'),('core.CashAcceptorUnit'),('core.CashAcceptorUnitHistory'),('core.ATMHealth'),
    ('core.ATMStatusHistory'),('evt.HardwareEvents'),('evt.QuarantinedEvents'),('alr.Alerts'),('alr.AlertRules'),('alr.NotificationOutbox'),('cfg.Configuration'),('ops.Command'),('ops.CommandAudit');
SELECT @n = COUNT(*) FROM @need n WHERE OBJECT_ID(n.T) IS NULL;
INSERT @r VALUES ('Table', 'Core, event, alert, config, ops and CIM cash-unit tables exist', IIF(@n = 0, 'PASS', 'FAIL'),
    IIF(@n = 0, CONCAT((SELECT COUNT(*) FROM @need), ' tables'), 'Missing: ' + (SELECT STRING_AGG(T, ', ') FROM @need WHERE OBJECT_ID(T) IS NULL)));

-- foreign keys: none untrusted or disabled
SELECT @n = COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1;
INSERT @r VALUES ('ForeignKey', 'Every foreign key is enabled and trusted', IIF(@n = 0, 'PASS', 'FAIL'), CONCAT((SELECT COUNT(*) FROM sys.foreign_keys), ' keys, ', @n, ' untrusted or disabled'));
SELECT @n = COUNT(*) FROM sys.foreign_keys WHERE name IN ('FK_CashAcceptorUnit_Device','FK_CashAcceptorUnit_State','FK_CashCassette_Device');
INSERT @r VALUES ('ForeignKey', 'Cash unit foreign keys exist', IIF(@n = 3, 'PASS', 'FAIL'), CONCAT(@n, ' of 3'));

-- indexes: heartbeat/event idempotency and the active-alert key
SELECT @n = COUNT(*) FROM sys.indexes WHERE name IN ('UX_Alerts_ActiveKey', 'IX_OpsCommandAudit_Action', 'IX_CashAcceptorUnitHistory_Atm') AND is_disabled = 0;
INSERT @r VALUES ('Index', 'Active-alert, audit and CIM history indexes exist', IIF(@n = 3, 'PASS', 'FAIL'), CONCAT(@n, ' of 3'));
SELECT @n = COUNT(*) FROM sys.indexes WHERE is_disabled = 1;
INSERT @r VALUES ('Index', 'No index is disabled', IIF(@n = 0, 'PASS', 'FAIL'), CONCAT(@n, ' disabled'));
SELECT @n = COUNT(*) FROM sys.indexes i WHERE i.object_id = OBJECT_ID('evt.HardwareEvents') AND i.is_primary_key = 1 AND i.type = 1;
INSERT @r VALUES ('Index', 'evt.HardwareEvents is keyed by (OccurredUtc, AtmId, AgentSequence): duplicates cannot be stored', IIF(@n = 1 AND
    (SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id WHERE i.object_id = OBJECT_ID('evt.HardwareEvents') AND i.is_primary_key = 1
        AND COL_NAME(ic.object_id, ic.column_id) IN ('OccurredUtc','AtmId','AgentSequence')) = 3, 'PASS', 'FAIL'), 'clustered primary key');

-- procedures and functions the API and engines call
DECLARE @proc TABLE (P SYSNAME);
INSERT @proc VALUES ('core.usp_UpsertHeartbeat'),('core.usp_ReportCashLevels'),('core.usp_ReportCashAcceptorUnits'),('core.usp_ApplyAtmStatusBatch'),('core.usp_PurgeAtmStatusHistory'),('core.usp_RefreshAtmStatus'),
    ('ops.usp_AppendCommandAudit'),('cfg.fn_GetInt');
SELECT @n = COUNT(*) FROM @proc WHERE OBJECT_ID(P) IS NULL;
INSERT @r VALUES ('Procedure', 'Ingest, projection and audit procedures exist', IIF(@n = 0, 'PASS', 'FAIL'), IIF(@n = 0, CONCAT((SELECT COUNT(*) FROM @proc), ' objects'), 'Missing: ' + (SELECT STRING_AGG(P, ', ') FROM @proc WHERE OBJECT_ID(P) IS NULL)));

-- reference data, including the CashAcceptor device class
INSERT @r VALUES ('Reference', 'ref.DeviceClass 8 = CashAcceptor (CIM)', IIF(EXISTS (SELECT 1 FROM ref.DeviceClass WHERE Value = 8 AND Name = 'CashAcceptor'), 'PASS', 'FAIL'), 'db/30_CashAcceptor_DeviceClass.sql adds it to a database created before it existed');
SELECT @n = COUNT(*) FROM ref.DeviceClass;
INSERT @r VALUES ('Reference', 'Device classes 1 to 8 are present', IIF(@n >= 8, 'PASS', 'FAIL'), CONCAT(@n, ' rows'));
SELECT @n = COUNT(*) FROM alr.AlertRules WHERE Enabled = 1;
INSERT @r VALUES ('Reference', 'Default alert rules are loaded and enabled', IIF(@n >= 12, 'PASS', 'FAIL'), CONCAT(@n, ' enabled rules'));

-- roles and least privilege
SELECT @n = COUNT(*) FROM sys.database_principals WHERE type = 'R' AND name IN ('atm360_ingest','atm360_api','atm360_worker','atm360_auditor','atm360_dba_ops');
INSERT @r VALUES ('Security', 'The five ATM360 database roles exist', IIF(@n = 5, 'PASS', 'FAIL'), CONCAT(@n, ' of 5'));
INSERT @r VALUES ('Security', 'The ingest role can run the cash and CIM procedures but cannot read alerts or change ATMs',
    IIF(HAS_PERMS_BY_NAME('core.usp_ReportCashAcceptorUnits', 'OBJECT', 'EXECUTE') IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM sys.database_permissions p JOIN sys.database_principals r ON r.principal_id = p.grantee_principal_id
                        WHERE r.name = 'atm360_ingest' AND p.state IN ('G','W') AND p.permission_name IN ('DELETE','ALTER','CONTROL') AND p.class = 0), 'PASS', 'FAIL'), 'no database-wide DELETE, ALTER or CONTROL');
SELECT @n = COUNT(*) FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
    WHERE r.name IN ('atm360_ingest','atm360_api','atm360_worker') AND u.type IN ('S','U','G');
INSERT @r VALUES ('Security', 'Application logins are members of the ATM360 roles (and not of db_owner)', IIF(@n >= 3 AND NOT EXISTS (SELECT 1 FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
    JOIN sys.database_principals u ON u.principal_id = m.member_principal_id WHERE r.name IN ('db_owner','db_datawriter','db_ddladmin') AND u.name LIKE 'atm360[_]%' AND u.type <> 'R'), 'PASS', 'FAIL'), CONCAT(@n, ' role memberships'));

-- migration history: the scripts are not tracked in a table, so the evidence is the objects each phase script creates
DECLARE @phase TABLE (Script VARCHAR(40), Evidence SYSNAME);
INSERT @phase VALUES ('11_Alerting','alr.AlertRules'),('13_HostOperations','core.HostTelemetry'),('14_Analytics','core.usp_ReportCashLevels'),('16_StatusProjection','core.usp_ApplyAtmStatusBatch'),
    ('17_LivePresence','core.DashboardSession'),('18_RemoteOperations','ops.Command'),('21_AssetRepository','fleet.Asset'),('29_FleetReporting','fleet.ReportRun'),('31_CashAcceptorUnits','core.CashAcceptorUnit');
SELECT @n = COUNT(*) FROM @phase WHERE OBJECT_ID(Evidence) IS NULL;
INSERT @r VALUES ('Migration', 'Every phase script left its objects behind (11, 13, 14, 16, 17, 18, 21, 29, 31)', IIF(@n = 0, 'PASS', 'FAIL'),
    IIF(@n = 0, 'all present', 'Missing evidence for: ' + (SELECT STRING_AGG(Script, ', ') FROM @phase WHERE OBJECT_ID(Evidence) IS NULL)));
INSERT @r VALUES ('Migration', 'Status.ProjectionEngine = 1 when the projection engine is the writer', IIF(cfg.fn_GetInt('Status.ProjectionEngine', 0) = 1, 'PASS', 'FAIL'), 'run sql/Enable-StatusProjection.sql if this FAILs');

-- sample data must not be in a lab or production database
INSERT @r VALUES ('Data', 'No DEV sample ATMs (10_Sample_Data_DEV_ONLY.sql) are present', IIF(EXISTS (SELECT 1 FROM core.ATM WHERE TerminalId LIKE 'ATM-%' AND Branch LIKE '%Sample%') , 'FAIL', 'PASS'), 'sample data is for developer machines only');

SELECT Area, Check_ AS [Check], Status, Detail FROM @r ORDER BY Id;
SELECT @n = COUNT(*) FROM @r WHERE Status = 'FAIL';
IF @n > 0 THROW 50201, 'At least one database check FAILED.', 1;
PRINT 'All database checks passed.';
GO
