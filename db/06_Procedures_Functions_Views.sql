/*==============================================================================
 ATM360 | Phase 3 | 06_Procedures_Functions_Views.sql
 Operational database objects: configuration helper, audit chain, heartbeat,
 partition maintenance, retention/archiving, read-model views.
 All procedures use fully-qualified names and parameterised dynamic SQL only
 where partition DDL requires it (object names are re-derived from object_id and
 QUOTENAME'd, never concatenated from caller input).
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

/*---------------------------------------------------------------- configuration */
CREATE OR ALTER FUNCTION cfg.fn_GetInt (@Key VARCHAR(100), @Default INT)
RETURNS INT
AS
BEGIN
    RETURN COALESCE((SELECT TOP (1) TRY_CONVERT(INT, c.ConfigValue)
                     FROM cfg.Configuration c
                     WHERE c.Scope = 'Global' AND c.ConfigKey = @Key), @Default);
END;
GO

/*---------------------------------------------------------------- audit chain */
CREATE OR ALTER PROCEDURE aud.usp_AppendAuditLog
    @ActorType     VARCHAR(16),
    @Actor         NVARCHAR(128),
    @Action        VARCHAR(64),
    @EntityType    VARCHAR(64),
    @EntityId      VARCHAR(64)      = NULL,
    @SourceIp      VARCHAR(45)      = NULL,
    @CorrelationId UNIQUEIDENTIFIER = NULL,
    @Details       NVARCHAR(2000)   = NULL,
    @OccurredUtc   DATETIME2(3)     = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    DECLARE @occ DATETIME2(3) = COALESCE(@OccurredUtc, SYSUTCDATETIME());
    DECLARE @prev BINARY(32), @id BIGINT, @hash BINARY(32);

    BEGIN TRANSACTION;
    -- single-row lock serialises writers so the chain has no forks
    SELECT @prev = LastHash FROM aud.AuditChainHead WITH (UPDLOCK, HOLDLOCK) WHERE ChainId = 1;
    SET @id = NEXT VALUE FOR aud.AuditIdSeq;
    SET @hash = HASHBYTES('SHA2_256', CONCAT(
        CONVERT(VARCHAR(20), @id), N'|', CONVERT(VARCHAR(30), @occ, 126), N'|', @ActorType, N'|', @Actor, N'|',
        @Action, N'|', @EntityType, N'|', COALESCE(@EntityId, N''), N'|', COALESCE(@SourceIp, N''), N'|',
        COALESCE(CONVERT(VARCHAR(36), @CorrelationId), N''), N'|', COALESCE(@Details, N''), N'|',
        CONVERT(VARCHAR(66), @prev, 2)));
    INSERT aud.AuditLog (OccurredUtc, AuditId, ActorType, Actor, Action, EntityType, EntityId, SourceIp,
                         CorrelationId, Details, PreviousHash, RowHash)
    VALUES (@occ, @id, @ActorType, @Actor, @Action, @EntityType, @EntityId, @SourceIp,
            @CorrelationId, @Details, @prev, @hash);
    UPDATE aud.AuditChainHead SET LastAuditId = @id, LastHash = @hash WHERE ChainId = 1;
    COMMIT TRANSACTION;
END;
GO

/* Returns every row whose content hash or chain link does not verify. Empty result = chain intact. */
CREATE OR ALTER PROCEDURE aud.usp_VerifyAuditChain
    @FromUtc DATETIME2(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    ;WITH ordered AS
    (
        SELECT l.*, LAG(l.RowHash) OVER (ORDER BY l.AuditId) AS PrevRowHash
        FROM aud.AuditLog l
        WHERE @FromUtc IS NULL OR l.OccurredUtc >= @FromUtc
    )
    SELECT o.AuditId, o.OccurredUtc,
           CASE WHEN o.RowHash <> HASHBYTES('SHA2_256', CONCAT(
                    CONVERT(VARCHAR(20), o.AuditId), N'|', CONVERT(VARCHAR(30), o.OccurredUtc, 126), N'|', o.ActorType, N'|',
                    o.Actor, N'|', o.Action, N'|', o.EntityType, N'|', COALESCE(o.EntityId, N''), N'|',
                    COALESCE(o.SourceIp, N''), N'|', COALESCE(CONVERT(VARCHAR(36), o.CorrelationId), N''), N'|',
                    COALESCE(o.Details, N''), N'|', CONVERT(VARCHAR(66), o.PreviousHash, 2)))
                THEN 'ContentHashMismatch' ELSE 'ChainLinkBroken' END AS Problem
    FROM ordered o
    WHERE o.RowHash <> HASHBYTES('SHA2_256', CONCAT(
                    CONVERT(VARCHAR(20), o.AuditId), N'|', CONVERT(VARCHAR(30), o.OccurredUtc, 126), N'|', o.ActorType, N'|',
                    o.Actor, N'|', o.Action, N'|', o.EntityType, N'|', COALESCE(o.EntityId, N''), N'|',
                    COALESCE(o.SourceIp, N''), N'|', COALESCE(CONVERT(VARCHAR(36), o.CorrelationId), N''), N'|',
                    COALESCE(o.Details, N''), N'|', CONVERT(VARCHAR(66), o.PreviousHash, 2)))
       OR (o.PrevRowHash IS NOT NULL AND o.PreviousHash <> o.PrevRowHash);
END;
GO

/*---------------------------------------------------------------- heartbeat */
CREATE OR ALTER PROCEDURE core.usp_UpsertHeartbeat
    @AtmId              INT,
    @AgentSequence      BIGINT,
    @SessionId          UNIQUEIDENTIFIER = NULL,
    @NodeName           NVARCHAR(64)     = NULL,
    @AgentUptimeSeconds BIGINT           = NULL,
    @BufferedEventCount INT              = NULL,
    @ClockOffsetMs      INT              = NULL,
    @SampleMinutes      INT              = 5
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    DECLARE @now DATETIME2(3) = SYSUTCDATETIME();

    UPDATE core.Heartbeat
       SET LastSeenUtc = @now, LastAgentSequence = @AgentSequence, SessionId = @SessionId, NodeName = @NodeName,
           AgentUptimeSeconds = @AgentUptimeSeconds, BufferedEventCount = @BufferedEventCount, ClockOffsetMs = @ClockOffsetMs
     WHERE AtmId = @AtmId;

    IF @@ROWCOUNT = 0
    BEGIN
        BEGIN TRY
            INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence, SessionId, NodeName,
                                   AgentUptimeSeconds, BufferedEventCount, ClockOffsetMs)
            VALUES (@AtmId, @now, @AgentSequence, @SessionId, @NodeName,
                    @AgentUptimeSeconds, @BufferedEventCount, @ClockOffsetMs);
        END TRY
        BEGIN CATCH
            IF ERROR_NUMBER() IN (2601, 2627)   -- concurrent first insert from a second node: fall back to update
                UPDATE core.Heartbeat
                   SET LastSeenUtc = @now, LastAgentSequence = @AgentSequence, SessionId = @SessionId, NodeName = @NodeName,
                       AgentUptimeSeconds = @AgentUptimeSeconds, BufferedEventCount = @BufferedEventCount, ClockOffsetMs = @ClockOffsetMs
                 WHERE AtmId = @AtmId;
            ELSE
                THROW;
        END CATCH;
    END;

    -- sampled history (one row per ATM per @SampleMinutes) for connectivity trends
    IF NOT EXISTS (SELECT 1 FROM core.HeartbeatSample
                   WHERE AtmId = @AtmId AND SampledUtc >= DATEADD(MINUTE, -@SampleMinutes, @now))
        INSERT core.HeartbeatSample (SampledUtc, AtmId, BufferedEventCount, ClockOffsetMs)
        VALUES (@now, @AtmId, @BufferedEventCount, @ClockOffsetMs);
END;
GO

/* ATMs whose last heartbeat is older than the threshold (or that never reported). */
CREATE OR ALTER PROCEDURE core.usp_GetSilentAtms
    @ThresholdSeconds INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t INT = COALESCE(@ThresholdSeconds, cfg.fn_GetInt('Heartbeat.SilentThresholdSeconds', 120));
    SELECT a.AtmId, a.TerminalId, a.Region, a.Connectivity, h.LastSeenUtc,
           DATEDIFF(SECOND, h.LastSeenUtc, SYSUTCDATETIME()) AS SilentSeconds
    FROM core.ATM a
    LEFT JOIN core.Heartbeat h ON h.AtmId = a.AtmId
    WHERE a.IsActive = 1
      AND (h.AtmId IS NULL OR h.LastSeenUtc < DATEADD(SECOND, -@t, SYSUTCDATETIME()));
END;
GO

/*---------------------------------------------------------------- partition helpers */
CREATE OR ALTER FUNCTION core.fn_PartitionBounds (@ObjectId INT)
RETURNS TABLE
AS RETURN
(
    SELECT p.partition_number AS PartitionNumber,
           CONVERT(DATETIME2(3), lo.value) AS LowerBound,   -- NULL for partition 1
           CONVERT(DATETIME2(3), hi.value) AS UpperBound,   -- NULL for the last partition
           p.rows AS [Rows]
    FROM sys.partitions p
    JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id AND i.index_id IN (0, 1)
    JOIN sys.partition_schemes s ON s.data_space_id = i.data_space_id
    LEFT JOIN sys.partition_range_values lo ON lo.function_id = s.function_id AND lo.boundary_id = p.partition_number - 1
    LEFT JOIN sys.partition_range_values hi ON hi.function_id = s.function_id AND hi.boundary_id = p.partition_number
    WHERE p.object_id = @ObjectId
);
GO

/* Keeps both partition functions rolling forward. Schedule daily (script 08). */
CREATE OR ALTER PROCEDURE core.usp_EnsurePartitions
    @MonthsAhead INT = 6,
    @YearsAhead  INT = 3
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @max DATETIME2(3), @target DATETIME2(3);

    SELECT @max = MAX(CONVERT(DATETIME2(3), r.value))
    FROM sys.partition_functions f JOIN sys.partition_range_values r ON r.function_id = f.function_id
    WHERE f.name = N'pf_MonthlyUtc';
    SET @target = DATEADD(MONTH, @MonthsAhead, DATEFROMPARTS(YEAR(SYSUTCDATETIME()), MONTH(SYSUTCDATETIME()), 1));
    WHILE @max < @target
    BEGIN
        SET @max = DATEADD(MONTH, 1, @max);
        ALTER PARTITION SCHEME ps_MonthlyUtc NEXT USED [FG_EVENTS];
        ALTER PARTITION FUNCTION pf_MonthlyUtc() SPLIT RANGE (@max);
    END;

    SELECT @max = MAX(CONVERT(DATETIME2(3), r.value))
    FROM sys.partition_functions f JOIN sys.partition_range_values r ON r.function_id = f.function_id
    WHERE f.name = N'pf_YearlyUtc';
    SET @target = DATEFROMPARTS(YEAR(SYSUTCDATETIME()) + @YearsAhead, 1, 1);
    WHILE @max < @target
    BEGIN
        SET @max = DATEADD(YEAR, 1, @max);
        ALTER PARTITION SCHEME ps_YearlyUtc NEXT USED [FG_ARCHIVE];
        ALTER PARTITION FUNCTION pf_YearlyUtc() SPLIT RANGE (@max);
    END;
END;
GO

CREATE OR ALTER PROCEDURE core.usp_TruncatePartition
    @ObjectId        INT,
    @PartitionNumber INT
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @name NVARCHAR(300) = QUOTENAME(OBJECT_SCHEMA_NAME(@ObjectId)) + N'.' + QUOTENAME(OBJECT_NAME(@ObjectId));
    IF OBJECT_NAME(@ObjectId) IS NULL THROW 50010, N'Unknown object id.', 1;
    DECLARE @sql NVARCHAR(MAX) = N'TRUNCATE TABLE ' + @name + N' WITH (PARTITIONS (' + CAST(@PartitionNumber AS NVARCHAR(10)) + N'));';
    EXEC sys.sp_executesql @sql;
END;
GO

/* Purges a time-series table: whole expired partitions are truncated (metadata-only,
   instant); the remainder of the boundary partition is deleted in small batches. */
CREATE OR ALTER PROCEDURE core.usp_PurgeTimeSeries
    @ObjectName NVARCHAR(260),
    @TimeColumn SYSNAME,
    @CutoffUtc  DATETIME2(3),
    @RowsDeleted BIGINT = 0 OUTPUT
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @obj INT = OBJECT_ID(@ObjectName);
    IF @obj IS NULL THROW 50011, N'Unknown table.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = @obj AND name = @TimeColumn)
        THROW 50012, N'Unknown time column.', 1;

    DECLARE @p INT;
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR
        SELECT PartitionNumber FROM core.fn_PartitionBounds(@obj)
        WHERE UpperBound IS NOT NULL AND UpperBound <= @CutoffUtc AND [Rows] > 0 ORDER BY PartitionNumber;
    OPEN c; FETCH NEXT FROM c INTO @p;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        DECLARE @n BIGINT = (SELECT [Rows] FROM core.fn_PartitionBounds(@obj) WHERE PartitionNumber = @p);
        EXEC core.usp_TruncatePartition @ObjectId = @obj, @PartitionNumber = @p;
        SET @RowsDeleted += @n;
        FETCH NEXT FROM c INTO @p;
    END;
    CLOSE c; DEALLOCATE c;

    DECLARE @sql NVARCHAR(MAX) =
        N'DELETE TOP (50000) FROM ' + QUOTENAME(OBJECT_SCHEMA_NAME(@obj)) + N'.' + QUOTENAME(OBJECT_NAME(@obj))
      + N' WHERE ' + QUOTENAME(@TimeColumn) + N' < @c; SET @n = @@ROWCOUNT;';
    DECLARE @batch INT = 1;
    WHILE @batch > 0
    BEGIN
        EXEC sys.sp_executesql @sql, N'@c DATETIME2(3), @n INT OUTPUT', @c = @CutoffUtc, @n = @batch OUTPUT;
        SET @RowsDeleted += @batch;
    END;
END;
GO

/* Moves whole expired partitions of evt.HardwareEvents to the columnstore archive.
   Copy day-by-day (bounded log use, restartable), verify counts, then truncate. */
CREATE OR ALTER PROCEDURE evt.usp_ArchiveExpiredEvents
    @HotDays INT = NULL,
    @RowsArchived BIGINT = 0 OUTPUT
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    DECLARE @hot INT = COALESCE(@HotDays, cfg.fn_GetInt('Retention.HardwareEvents.HotDays', 90));
    DECLARE @cutoff DATETIME2(3) = DATEADD(DAY, -@hot, SYSUTCDATETIME());
    DECLARE @obj INT = OBJECT_ID(N'evt.HardwareEvents');
    DECLARE @p INT, @lo DATETIME2(3), @hi DATETIME2(3), @d DATETIME2(3), @src BIGINT, @dst BIGINT;

    DECLARE c CURSOR LOCAL FAST_FORWARD FOR
        SELECT PartitionNumber, COALESCE(LowerBound, CONVERT(DATETIME2(3), '2000-01-01')), UpperBound
        FROM core.fn_PartitionBounds(@obj)
        WHERE UpperBound IS NOT NULL AND UpperBound <= @cutoff AND [Rows] > 0 ORDER BY PartitionNumber;
    OPEN c; FETCH NEXT FROM c INTO @p, @lo, @hi;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @d = @lo;
        WHILE @d < @hi
        BEGIN
            DELETE FROM evt.HardwareEvents_Archive WHERE OccurredUtc >= @d AND OccurredUtc < DATEADD(DAY, 1, @d); -- restart safety
            INSERT evt.HardwareEvents_Archive
                (OccurredUtc, AtmId, AgentSequence, EventId, DeviceId, VendorType, EventClass, EventType, Severity,
                 DeviceState, DeviceTimeUtc, ReceivedUtc, Replayed, CorrelationKey, Attributes)
            SELECT OccurredUtc, AtmId, AgentSequence, EventId, DeviceId, VendorType, EventClass, EventType, Severity,
                   DeviceState, DeviceTimeUtc, ReceivedUtc, Replayed, CorrelationKey, Attributes
            FROM evt.HardwareEvents
            WHERE OccurredUtc >= @d AND OccurredUtc < DATEADD(DAY, 1, @d);
            SET @d = DATEADD(DAY, 1, @d);
        END;

        SELECT @src = COUNT_BIG(*) FROM evt.HardwareEvents WHERE OccurredUtc >= @lo AND OccurredUtc < @hi;
        SELECT @dst = COUNT_BIG(*) FROM evt.HardwareEvents_Archive WHERE OccurredUtc >= @lo AND OccurredUtc < @hi;
        IF @src <> @dst
        BEGIN
            DECLARE @msg NVARCHAR(400) = CONCAT(N'Archive verification failed for partition ', @p, N': source=', @src, N' archive=', @dst);
            THROW 50020, @msg, 1;
        END;
        EXEC core.usp_TruncatePartition @ObjectId = @obj, @PartitionNumber = @p;
        SET @RowsArchived += @src;
        FETCH NEXT FROM c INTO @p, @lo, @hi;
    END;
    CLOSE c; DEALLOCATE c;
END;
GO

/*---------------------------------------------------------------- retention orchestrator */
CREATE OR ALTER PROCEDURE core.usp_ApplyRetention
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @archived BIGINT = 0, @archPurged BIGINT = 0, @hb BIGINT = 0, @cash BIGINT = 0, @health BIGINT = 0,
            @audit BIGINT = 0, @alertsMoved INT = 0, @alertsPurged INT = 0, @quar INT = 0, @cut DATETIME2(3), @n INT;

    -- 1. hot -> archive (events)
    EXEC evt.usp_ArchiveExpiredEvents @RowsArchived = @archived OUTPUT;

    -- 2. archive expiry (events), total retention in months from event time
    SET @cut = DATEADD(MONTH, -cfg.fn_GetInt('Retention.HardwareEvents.TotalMonths', 25), @now);
    EXEC core.usp_PurgeTimeSeries N'evt.HardwareEvents_Archive', N'OccurredUtc', @cut, @archPurged OUTPUT;

    -- 3. other time-series tables
    SET @cut = DATEADD(DAY, -cfg.fn_GetInt('Retention.HeartbeatSample.Days', 14), @now);
    EXEC core.usp_PurgeTimeSeries N'core.HeartbeatSample', N'SampledUtc', @cut, @hb OUTPUT;
    SET @cut = DATEADD(MONTH, -cfg.fn_GetInt('Retention.CashLevelHistory.Months', 25), @now);
    EXEC core.usp_PurgeTimeSeries N'core.CashLevelHistory', N'ObservedUtc', @cut, @cash OUTPUT;
    SET @cut = DATEADD(MONTH, -cfg.fn_GetInt('Retention.ATMHealthHistory.Months', 13), @now);
    EXEC core.usp_PurgeTimeSeries N'core.ATMHealthHistory', N'CalculatedUtc', @cut, @health OUTPUT;

    -- 4. audit log: purge is OFF unless explicitly enabled (regulatory retention, export first)
    IF cfg.fn_GetInt('Retention.AuditLog.PurgeEnabled', 0) = 1
    BEGIN
        SET @cut = DATEADD(YEAR, -cfg.fn_GetInt('Retention.AuditLog.Years', 7), @now);
        EXEC core.usp_PurgeTimeSeries N'aud.AuditLog', N'OccurredUtc', @cut, @audit OUTPUT;
    END;

    -- 5. quarantine
    SET @cut = DATEADD(DAY, -cfg.fn_GetInt('Retention.QuarantinedEvents.Days', 30), @now);
    SET @n = 1;
    WHILE @n > 0
    BEGIN
        DELETE TOP (10000) FROM evt.QuarantinedEvents WHERE ReceivedUtc < @cut;
        SET @n = @@ROWCOUNT; SET @quar += @n;
    END;

    -- 6. alerts: resolved/closed older than N months move to the archive tables (batch of 1000 alerts per transaction)
    SET @cut = DATEADD(MONTH, -cfg.fn_GetInt('Retention.Alerts.OnlineMonths', 24), @now);
    DECLARE @ids TABLE (AlertId BIGINT NOT NULL PRIMARY KEY);
    WHILE 1 = 1
    BEGIN
        DELETE FROM @ids;
        INSERT @ids (AlertId) SELECT TOP (1000) AlertId FROM alr.Alerts WHERE State >= 4 AND ResolvedUtc < @cut ORDER BY ResolvedUtc;
        IF @@ROWCOUNT = 0 BREAK;
        BEGIN TRANSACTION;
            INSERT alr.AlertHistory_Archive (AlertId, HistoryId, AtUtc, Action, Actor, FromState, ToState, Notes)
                SELECT h.AlertId, h.HistoryId, h.AtUtc, h.Action, h.Actor, h.FromState, h.ToState, h.Notes
                FROM alr.AlertHistory h JOIN @ids i ON i.AlertId = h.AlertId;
            DELETE h FROM alr.AlertHistory h JOIN @ids i ON i.AlertId = h.AlertId;
            INSERT alr.Alerts_Archive (AlertId, AlertUid, AtmId, DeviceId, AlertType, Title, Severity, State, CorrelationKey,
                OccurrenceCount, FirstSeenUtc, LastSeenUtc, AcknowledgedUtc, AcknowledgedBy, SuppressedUntilUtc, ResolvedUtc,
                ResolutionReason, CausedByEventId, CausedByOccurredUtc, Replayed, CreatedUtc)
                SELECT a.AlertId, a.AlertUid, a.AtmId, a.DeviceId, a.AlertType, a.Title, a.Severity, a.State, a.CorrelationKey,
                       a.OccurrenceCount, a.FirstSeenUtc, a.LastSeenUtc, a.AcknowledgedUtc, a.AcknowledgedBy, a.SuppressedUntilUtc,
                       a.ResolvedUtc, a.ResolutionReason, a.CausedByEventId, a.CausedByOccurredUtc, a.Replayed, a.CreatedUtc
                FROM alr.Alerts a JOIN @ids i ON i.AlertId = a.AlertId;
            DELETE a FROM alr.Alerts a JOIN @ids i ON i.AlertId = a.AlertId;
            SET @alertsMoved += (SELECT COUNT(*) FROM @ids);
        COMMIT TRANSACTION;
    END;

    -- 7. alert archive expiry
    SET @cut = DATEADD(YEAR, -cfg.fn_GetInt('Retention.AlertsArchive.Years', 7), @now);
    WHILE 1 = 1
    BEGIN
        DELETE FROM @ids;
        INSERT @ids (AlertId) SELECT TOP (1000) AlertId FROM alr.Alerts_Archive WHERE ResolvedUtc < @cut ORDER BY ResolvedUtc;
        IF @@ROWCOUNT = 0 BREAK;
        BEGIN TRANSACTION;
            DELETE h FROM alr.AlertHistory_Archive h JOIN @ids i ON i.AlertId = h.AlertId;
            DELETE a FROM alr.Alerts_Archive a JOIN @ids i ON i.AlertId = a.AlertId;
            SET @alertsPurged += (SELECT COUNT(*) FROM @ids);
        COMMIT TRANSACTION;
    END;

    DECLARE @details NVARCHAR(2000) = CONCAT(
        N'{"eventsArchived":', @archived, N',"archiveEventsPurged":', @archPurged, N',"heartbeatSamplesPurged":', @hb,
        N',"cashHistoryPurged":', @cash, N',"healthHistoryPurged":', @health, N',"auditPurged":', @audit,
        N',"quarantinePurged":', @quar, N',"alertsArchived":', @alertsMoved, N',"alertsPurged":', @alertsPurged, N'}');
    EXEC aud.usp_AppendAuditLog @ActorType = 'System', @Actor = N'core.usp_ApplyRetention', @Action = 'RetentionRun',
                                @EntityType = 'Database', @Details = @details;
END;
GO

/* Re-compresses cold event partitions to PAGE (hot partitions stay ROW for ingest speed). */
CREATE OR ALTER PROCEDURE core.usp_CompressColdEventPartitions
    @OlderThanDays INT = 7
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @obj INT = OBJECT_ID(N'evt.HardwareEvents');
    DECLARE @cut DATETIME2(3) = DATEADD(DAY, -@OlderThanDays, SYSUTCDATETIME());
    DECLARE @online NVARCHAR(10) = CASE WHEN SERVERPROPERTY('EngineEdition') = 3 THEN N'ON' ELSE N'OFF' END;
    DECLARE @p INT, @sql NVARCHAR(MAX);
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR
        SELECT b.PartitionNumber
        FROM core.fn_PartitionBounds(@obj) b
        JOIN sys.partitions sp ON sp.object_id = @obj AND sp.index_id = 1 AND sp.partition_number = b.PartitionNumber
        WHERE b.UpperBound IS NOT NULL AND b.UpperBound <= @cut AND b.[Rows] > 0 AND sp.data_compression_desc <> N'PAGE'
        ORDER BY b.PartitionNumber;
    OPEN c; FETCH NEXT FROM c INTO @p;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @sql = N'ALTER INDEX ALL ON evt.HardwareEvents REBUILD PARTITION = ' + CAST(@p AS NVARCHAR(10))
                 + N' WITH (DATA_COMPRESSION = PAGE, SORT_IN_TEMPDB = ON, ONLINE = ' + @online + N');';
        EXEC sys.sp_executesql @sql;
        FETCH NEXT FROM c INTO @p;
    END;
    CLOSE c; DEALLOCATE c;
END;
GO

/*---------------------------------------------------------------- read-model views */
CREATE OR ALTER VIEW core.vw_AtmCurrentState
AS
SELECT a.AtmId, a.AtmUid, a.TerminalId, v.VendorType, v.Name AS VendorName, a.Model, a.Branch, a.City, a.Region,
       a.SiteCriticality, a.Connectivity, a.Operational, a.StatusSinceUtc,
       CAST(CASE WHEN a.MaintenanceStartUtc <= SYSUTCDATETIME() AND a.MaintenanceEndUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END AS BIT) AS InMaintenance,
       h.OverallScore, h.HealthState, h.CalculatedUtc AS HealthCalculatedUtc,
       hb.LastSeenUtc, hb.BufferedEventCount
FROM core.ATM a
JOIN core.ATMVendor v ON v.VendorId = a.VendorId
LEFT JOIN core.ATMHealth h ON h.AtmId = a.AtmId
LEFT JOIN core.Heartbeat hb ON hb.AtmId = a.AtmId
WHERE a.IsActive = 1;
GO
CREATE OR ALTER VIEW core.vw_CashAttention
AS
SELECT a.AtmId, a.TerminalId, a.Region, d.DeviceId, d.LogicalName, c.CassetteId, c.UnitNumber, c.CassetteType,
       c.CurrencyCode, c.FaceValue, c.NoteCount, c.Capacity, c.PercentFull, c.CashState, c.DataQualityFlag, c.ObservedUtc
FROM core.CashCassette c
JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId AND d.IsActive = 1
JOIN core.ATM a ON a.AtmId = d.AtmId AND a.IsActive = 1
WHERE c.CashState >= 2 AND c.CashState <> 8;
GO
