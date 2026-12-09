/*==============================================================================
 ATM360 | Phase 3 | tests/Smoke_Tests.sql
 Self-checking behavioural tests for the database objects. Run on a DEVELOPMENT
 database after scripts 00-10 (it uses the SAMPLE-* ATMs, and restores the
 configuration values it changes). Any failure raises an error and stops.
 sqlcmd -b -v DatabaseName=ATM360 -i Smoke_Tests.sql
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
SET NOCOUNT ON;
DECLARE @atm INT = (SELECT AtmId FROM core.ATM WHERE TerminalId = N'SAMPLE-DN-001');
DECLARE @now DATETIME2(3) = SYSUTCDATETIME(), @n INT;

/* T1 heartbeat upsert: insert, then update, then sampled history is not duplicated */
DELETE FROM core.Heartbeat WHERE AtmId = @atm;
DELETE FROM core.HeartbeatSample WHERE AtmId = @atm;
EXEC core.usp_UpsertHeartbeat @AtmId = @atm, @AgentSequence = 1, @NodeName = N'test';
EXEC core.usp_UpsertHeartbeat @AtmId = @atm, @AgentSequence = 2, @NodeName = N'test';
IF (SELECT LastAgentSequence FROM core.Heartbeat WHERE AtmId = @atm) <> 2 THROW 60001, N'T1 heartbeat not updated', 1;
IF (SELECT COUNT(*) FROM core.HeartbeatSample WHERE AtmId = @atm) <> 1 THROW 60002, N'T1 heartbeat sample duplicated', 1;
PRINT 'PASS T1 heartbeat upsert';

/* T2 silent ATM sweep finds the seeded silent ATM and not a fresh one */
DECLARE @silent TABLE (AtmId INT, TerminalId NVARCHAR(32), Region NVARCHAR(100), Connectivity TINYINT, LastSeenUtc DATETIME2(3), SilentSeconds INT);
INSERT @silent EXEC core.usp_GetSilentAtms @ThresholdSeconds = 120;
IF NOT EXISTS (SELECT 1 FROM @silent WHERE TerminalId = N'SAMPLE-DN-002') THROW 60003, N'T2 silent ATM not found', 1;
IF EXISTS (SELECT 1 FROM @silent WHERE TerminalId = N'SAMPLE-DN-001') THROW 60004, N'T2 healthy ATM reported silent', 1;
PRINT 'PASS T2 silent ATM sweep';

/* T3 idempotency: re-inserting the same (OccurredUtc, AtmId, AgentSequence) fails with 2627 */
DECLARE @t DATETIME2(3) = DATEADD(MINUTE, -5, @now), @err INT = 0;
INSERT evt.HardwareEvents (OccurredUtc, AtmId, AgentSequence, EventId, VendorType, EventClass, EventType, Severity, DeviceTimeUtc, ReceivedUtc)
VALUES (@t, @atm, 900001, NEWID(), 1, 5, 'SmokeTest', 1, @t, @t);
BEGIN TRY
    INSERT evt.HardwareEvents (OccurredUtc, AtmId, AgentSequence, EventId, VendorType, EventClass, EventType, Severity, DeviceTimeUtc, ReceivedUtc)
    VALUES (@t, @atm, 900001, NEWID(), 1, 5, 'SmokeTest', 1, @t, @t);
END TRY
BEGIN CATCH SET @err = ERROR_NUMBER(); END CATCH;
IF @err <> 2627 THROW 60005, N'T3 duplicate event was not rejected', 1;
DELETE FROM evt.HardwareEvents WHERE AtmId = @atm AND AgentSequence = 900001;
PRINT 'PASS T3 event idempotency key';

/* T4 one live alert per (ATM, device, type): second insert rejected, resolved one allowed */
DECLARE @dev INT = (SELECT TOP (1) DeviceId FROM core.ATMDevice WHERE AtmId = @atm AND DeviceClass = 4);
INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, FirstSeenUtc, LastSeenUtc) VALUES (@atm, @dev, 'SmokeTest', N'smoke', 2, @now, @now);
SET @err = 0;
BEGIN TRY
    INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, FirstSeenUtc, LastSeenUtc) VALUES (@atm, @dev, 'SmokeTest', N'smoke dup', 2, @now, @now);
END TRY
BEGIN CATCH SET @err = ERROR_NUMBER(); END CATCH;
IF @err <> 2601 THROW 60006, N'T4 duplicate live alert was not rejected', 1;
UPDATE alr.Alerts SET State = 4, ResolvedUtc = @now, ResolutionReason = N'smoke' WHERE AtmId = @atm AND AlertType = 'SmokeTest';
INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, FirstSeenUtc, LastSeenUtc) VALUES (@atm, @dev, 'SmokeTest', N'smoke again', 2, @now, @now);
DELETE FROM alr.Alerts WHERE AtmId = @atm AND AlertType = 'SmokeTest';
PRINT 'PASS T4 alert dedupe rule';

/* T5 check constraints: cassette thresholds, resolved-needs-reason */
SET @err = 0;
BEGIN TRY UPDATE core.CashCassette SET LowThreshold = HighThreshold WHERE CassetteId = (SELECT MIN(CassetteId) FROM core.CashCassette); END TRY
BEGIN CATCH SET @err = ERROR_NUMBER(); END CATCH;
IF @err <> 547 THROW 60007, N'T5 threshold constraint missing', 1;
SET @err = 0;
BEGIN TRY UPDATE alr.Alerts SET State = 4 WHERE AlertId = (SELECT MIN(AlertId) FROM alr.Alerts WHERE State = 1); END TRY
BEGIN CATCH SET @err = ERROR_NUMBER(); END CATCH;
IF @err <> 547 THROW 60008, N'T5 resolved-needs-reason constraint missing', 1;
PRINT 'PASS T5 check constraints';

/* T6 audit chain: intact, then detect tampering (done as dbo inside a rolled-back transaction) */
EXEC aud.usp_AppendAuditLog @ActorType = 'System', @Actor = N'smoke', @Action = 'SmokeTest', @EntityType = 'Test', @Details = N'{"a":1}';
EXEC aud.usp_AppendAuditLog @ActorType = 'System', @Actor = N'smoke', @Action = 'SmokeTest', @EntityType = 'Test', @Details = N'{"a":2}';
DECLARE @bad TABLE (AuditId BIGINT, OccurredUtc DATETIME2(3), Problem VARCHAR(30));
INSERT @bad EXEC aud.usp_VerifyAuditChain;
IF EXISTS (SELECT 1 FROM @bad) THROW 60009, N'T6 intact chain reported broken', 1;
BEGIN TRANSACTION;
    UPDATE TOP (1) aud.AuditLog SET Actor = N'tampered' WHERE AuditId = (SELECT MAX(AuditId) - 1 FROM aud.AuditLog);
    INSERT @bad EXEC aud.usp_VerifyAuditChain;
ROLLBACK TRANSACTION;
IF NOT EXISTS (SELECT 1 FROM @bad) THROW 60010, N'T6 tampering not detected', 1;
PRINT 'PASS T6 audit hash chain';

/* T7 partition maintenance: ensure adds future partitions, idempotent */
DECLARE @before INT = (SELECT COUNT(*) FROM sys.partition_range_values r JOIN sys.partition_functions f ON f.function_id = r.function_id WHERE f.name = 'pf_MonthlyUtc');
DECLARE @ahead INT = 2 + DATEDIFF(MONTH, @now, (SELECT MAX(CONVERT(DATETIME2(3), r.value)) FROM sys.partition_range_values r JOIN sys.partition_functions f ON f.function_id = r.function_id WHERE f.name = 'pf_MonthlyUtc'));
EXEC core.usp_EnsurePartitions @MonthsAhead = @ahead, @YearsAhead = 5;
DECLARE @after INT = (SELECT COUNT(*) FROM sys.partition_range_values r JOIN sys.partition_functions f ON f.function_id = r.function_id WHERE f.name = 'pf_MonthlyUtc');
IF @after <= @before THROW 60011, N'T7 no partitions added', 1;
EXEC core.usp_EnsurePartitions @MonthsAhead = @ahead, @YearsAhead = 5;
IF @after <> (SELECT COUNT(*) FROM sys.partition_range_values r JOIN sys.partition_functions f ON f.function_id = r.function_id WHERE f.name = 'pf_MonthlyUtc')
    THROW 60012, N'T7 ensure not idempotent', 1;
PRINT 'PASS T7 partition roll-forward';

/* T8 retention: last month's events move to the columnstore archive, source partition emptied.
   HotDays = 0 makes every fully elapsed monthly partition eligible. */
DECLARE @prevMonth DATETIME2(3) = DATEADD(DAY, 10, DATEADD(MONTH, -1, DATEFROMPARTS(YEAR(@now), MONTH(@now), 1)));
INSERT evt.HardwareEvents (OccurredUtc, AtmId, AgentSequence, EventId, VendorType, EventClass, EventType, Severity, DeviceTimeUtc, ReceivedUtc)
SELECT DATEADD(MINUTE, v.n, @prevMonth), @atm, 910000 + v.n, NEWID(), 1, 5, 'RetentionTest', 1, DATEADD(MINUTE, v.n, @prevMonth), DATEADD(MINUTE, v.n, @prevMonth)
FROM (VALUES (1), (2), (3), (4), (5)) v (n);
DECLARE @oldHot NVARCHAR(2000) = (SELECT ConfigValue FROM cfg.Configuration WHERE ConfigKey = 'Retention.HardwareEvents.HotDays');
UPDATE cfg.Configuration SET ConfigValue = N'0' WHERE ConfigKey = 'Retention.HardwareEvents.HotDays';
EXEC core.usp_ApplyRetention;
UPDATE cfg.Configuration SET ConfigValue = @oldHot WHERE ConfigKey = 'Retention.HardwareEvents.HotDays';
IF EXISTS (SELECT 1 FROM evt.HardwareEvents WHERE EventType = 'RetentionTest') THROW 60013, N'T8 source rows still present', 1;
IF (SELECT COUNT(*) FROM evt.HardwareEvents_Archive WHERE EventType = 'RetentionTest') <> 5 THROW 60014, N'T8 archive row count wrong', 1;
IF NOT EXISTS (SELECT 1 FROM aud.AuditLog WHERE Action = 'RetentionRun') THROW 60015, N'T8 retention run not audited', 1;
DELETE FROM evt.HardwareEvents_Archive WHERE EventType = 'RetentionTest';
PRINT 'PASS T8 retention archives and truncates partitions';

/* T9 alert retention: old resolved alert moves with its history to the archive tables */
INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc, ResolvedUtc, ResolutionReason)
VALUES (@atm, NULL, 'OldAlertTest', N'old', 2, 4, DATEADD(MONTH, -30, @now), DATEADD(MONTH, -30, @now), DATEADD(MONTH, -30, @now), N'test');
DECLARE @aid BIGINT = (SELECT AlertId FROM alr.Alerts WHERE AlertType = 'OldAlertTest');
INSERT alr.AlertHistory (AlertId, Action, Actor, FromState, ToState) VALUES (@aid, 1, N'test', NULL, 1);
EXEC core.usp_ApplyRetention;
IF EXISTS (SELECT 1 FROM alr.Alerts WHERE AlertId = @aid) THROW 60016, N'T9 old alert not moved', 1;
IF NOT EXISTS (SELECT 1 FROM alr.Alerts_Archive WHERE AlertId = @aid) THROW 60017, N'T9 alert missing in archive', 1;
IF NOT EXISTS (SELECT 1 FROM alr.AlertHistory_Archive WHERE AlertId = @aid) THROW 60018, N'T9 history missing in archive', 1;
DELETE FROM alr.AlertHistory_Archive WHERE AlertId = @aid; DELETE FROM alr.Alerts_Archive WHERE AlertId = @aid;
PRINT 'PASS T9 alert archiving';

/* T10 temporal configuration keeps history */
UPDATE cfg.Configuration SET ConfigValue = N'45' WHERE ConfigKey = 'Heartbeat.IntervalSeconds';
IF NOT EXISTS (SELECT 1 FROM cfg.ConfigurationHistory WHERE ConfigKey = 'Heartbeat.IntervalSeconds' AND ConfigValue = N'30') THROW 60019, N'T10 no config history', 1;
UPDATE cfg.Configuration SET ConfigValue = N'30' WHERE ConfigKey = 'Heartbeat.IntervalSeconds';
PRINT 'PASS T10 configuration history';

/* T11 cold-partition compression runs without error */
EXEC core.usp_CompressColdEventPartitions @OlderThanDays = 0;
PRINT 'PASS T11 compression procedure';

/* T12 read-model views return rows */
IF (SELECT COUNT(*) FROM core.vw_AtmCurrentState) <> 10 THROW 60020, N'T12 current-state view wrong', 1;
IF NOT EXISTS (SELECT 1 FROM core.vw_CashAttention) THROW 60021, N'T12 cash-attention view empty', 1;
PRINT 'PASS T12 read-model views';
GO

/* T13 least privilege: the ingest role can append events and write audit through the procedure only */
CREATE USER smoke_ingest WITHOUT LOGIN;
ALTER ROLE atm360_ingest ADD MEMBER smoke_ingest;
DECLARE @r1 INT = 0, @r2 INT = 0, @r3 INT = 0, @r4 INT = 0;
EXECUTE AS USER = 'smoke_ingest';
    BEGIN TRY INSERT aud.AuditLog (OccurredUtc, AuditId, ActorType, Actor, Action, EntityType, PreviousHash, RowHash)
              VALUES (SYSUTCDATETIME(), -1, 'User', N'x', 'x', 'x', 0x00, 0x00); END TRY BEGIN CATCH SET @r1 = ERROR_NUMBER(); END CATCH;
    BEGIN TRY DELETE FROM evt.HardwareEvents WHERE 1 = 0; END TRY BEGIN CATCH SET @r2 = ERROR_NUMBER(); END CATCH;
    BEGIN TRY EXEC aud.usp_AppendAuditLog @ActorType = 'Agent', @Actor = N'smoke', @Action = 'SmokeTest', @EntityType = 'Test'; END TRY BEGIN CATCH SET @r3 = ERROR_NUMBER(); END CATCH;
    BEGIN TRY SELECT TOP (1) 1 FROM alr.Alerts; END TRY BEGIN CATCH SET @r4 = ERROR_NUMBER(); END CATCH;
REVERT;
ALTER ROLE atm360_ingest DROP MEMBER smoke_ingest;
DROP USER smoke_ingest;
IF @r1 <> 229 THROW 60022, N'T13 direct audit insert was not denied', 1;
IF @r2 <> 229 THROW 60023, N'T13 event delete was not denied', 1;
IF @r3 <> 0   THROW 60024, N'T13 audit procedure not executable by ingest role', 1;
IF @r4 <> 229 THROW 60025, N'T13 ingest role can read alerts', 1;
PRINT 'PASS T13 least-privilege roles';
GO
