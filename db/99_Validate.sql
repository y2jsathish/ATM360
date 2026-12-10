/*==============================================================================
 ATM360 | Phase 3 | 99_Validate.sql
 Post-deployment checks. Every query labelled FAIL must return zero rows.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
SET NOCOUNT ON;

SELECT 'FAIL: untrusted or disabled constraint' AS Check_, OBJECT_SCHEMA_NAME(parent_object_id) + '.' + OBJECT_NAME(parent_object_id) AS TableName, name
FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1
UNION ALL
SELECT 'FAIL: untrusted or disabled check', OBJECT_SCHEMA_NAME(parent_object_id) + '.' + OBJECT_NAME(parent_object_id), name
FROM sys.check_constraints WHERE is_not_trusted = 1 OR is_disabled = 1;

SELECT 'FAIL: table without primary key' AS Check_, s.name + '.' + t.name AS TableName
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name IN ('ref','core','evt','alr','cfg','aud','ops') AND t.temporal_type <> 1
  AND NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.is_primary_key = 1)
  AND t.name <> 'HardwareEvents_Archive';

SELECT 'FAIL: partitioned table not aligned to expected scheme' AS Check_, OBJECT_NAME(i.object_id) AS TableName, ds.name AS SchemeName
FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
WHERE ds.type = 'PS' AND ds.name NOT IN ('ps_MonthlyUtc', 'ps_YearlyUtc');

SELECT 'FAIL: fewer than 3 future monthly partitions' AS Check_, COUNT(*) AS FutureBoundaries
FROM sys.partition_functions f JOIN sys.partition_range_values r ON r.function_id = f.function_id
WHERE f.name = N'pf_MonthlyUtc' AND CONVERT(DATETIME2(3), r.value) > SYSUTCDATETIME()
HAVING COUNT(*) < 3;

DECLARE @bad TABLE (AuditId BIGINT, OccurredUtc DATETIME2(3), Problem VARCHAR(30));
INSERT @bad EXEC aud.usp_VerifyAuditChain;
SELECT 'FAIL: audit chain broken' AS Check_, * FROM @bad;

/* Phase 17: the command audit chain must still link (the HMAC check is done by the application). Skipped when script 18 has not been run. */
IF OBJECT_ID('ops.usp_VerifyCommandAuditLinks') IS NOT NULL
BEGIN
    DECLARE @opsBad TABLE (Seq BIGINT, Problem VARCHAR(30));
    INSERT @opsBad EXEC ops.usp_VerifyCommandAuditLinks;
    SELECT 'FAIL: remote operations audit chain broken' AS Check_, * FROM @opsBad;
END;

/* informational */
SELECT 'INFO: row counts' AS Check_, 'core.ATM' AS TableName, COUNT(*) AS Rows_ FROM core.ATM
UNION ALL SELECT 'INFO: row counts', 'core.ATMDevice', COUNT(*) FROM core.ATMDevice
UNION ALL SELECT 'INFO: row counts', 'core.CashCassette', COUNT(*) FROM core.CashCassette
UNION ALL SELECT 'INFO: row counts', 'evt.HardwareEvents', COUNT(*) FROM evt.HardwareEvents
UNION ALL SELECT 'INFO: row counts', 'alr.Alerts', COUNT(*) FROM alr.Alerts;

/* partition elimination spot check: the plan for this query must touch 1-2 partitions */
SELECT TOP (20) OccurredUtc, EventType, Severity FROM evt.HardwareEvents
WHERE OccurredUtc >= DATEADD(DAY, -1, SYSUTCDATETIME()) AND AtmId = 1 ORDER BY OccurredUtc DESC;
GO
