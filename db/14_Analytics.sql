/*==============================================================================
 ATM360 | Phase 14 | 14_Analytics.sql
 Predictive analytics needs history. Nothing recorded cash levels before this
 phase (core.CashCassette and core.CashLevelHistory existed but no path wrote
 them), so this script adds that path: the agent reports the cash units of each
 dispenser or recycler and core.usp_ReportCashLevels keeps the current state in
 core.CashCassette and a history row in core.CashLevelHistory.
 Additive; run after 13_HostOperations.sql. Re-runnable.
 The procedure is owned by dbo, so the ingest login needs no table permission.
 Analytics themselves are computed on read from existing tables (alr.Alerts,
 core.CashLevelHistory); nothing else is stored.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

/* One history row when the count changed (at most one every 10 minutes, which bounds the table), when the cassette was replenished, or when the last row is an hour old (so a quiet cassette still has
   a recent point and a forecast can tell "no withdrawals" from "no data"). A replenishment is a rise of at least 25% of capacity (and at least 50
   notes) in one report: ordinary deposits into a recycler are smaller than that between reports. */
CREATE OR ALTER PROCEDURE core.usp_ReportCashLevels
    @AtmId       INT,
    @ObservedUtc DATETIME2(3),
    @UnitsJson   NVARCHAR(MAX),
    @Accepted    INT OUTPUT,
    @Skipped     INT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF ISJSON(@UnitsJson) <> 1 THROW 50001, 'UnitsJson is not valid JSON.', 1;

    DECLARE @u TABLE
    (
        DeviceClass TINYINT NOT NULL, LogicalName NVARCHAR(64) NOT NULL, UnitNumber SMALLINT NOT NULL, CassetteType TINYINT NOT NULL,
        CurrencyCode CHAR(3) NULL, FaceValue INT NULL, NoteCount INT NOT NULL, Capacity INT NOT NULL, LowThreshold INT NOT NULL, HighThreshold INT NOT NULL,
        CashState TINYINT NOT NULL, PRIMARY KEY (DeviceClass, LogicalName, UnitNumber)
    );
    INSERT @u
    SELECT j.DeviceClass, j.LogicalName, j.UnitNumber, j.CassetteType, j.CurrencyCode, j.FaceValue, j.NoteCount, j.Capacity, j.LowThreshold, j.HighThreshold, j.CashState
    FROM OPENJSON(@UnitsJson) WITH
    (
        DeviceClass TINYINT '$.deviceClass', LogicalName NVARCHAR(64) '$.logicalName', UnitNumber SMALLINT '$.unitNumber', CassetteType TINYINT '$.cassetteType',
        CurrencyCode CHAR(3) '$.currency', FaceValue INT '$.faceValue', NoteCount INT '$.count', Capacity INT '$.capacity',
        LowThreshold INT '$.lowThreshold', HighThreshold INT '$.highThreshold', CashState TINYINT '$.cashState'
    ) j
    WHERE j.NoteCount >= 0 AND j.Capacity > 0 AND j.DeviceClass IN (2, 3)
      AND j.CashState IN (SELECT Value FROM ref.CashState) AND j.CassetteType IN (SELECT Value FROM ref.CassetteType)
      AND j.LogicalName IS NOT NULL AND LEN(j.LogicalName) > 0;
    SET @Accepted = @@ROWCOUNT;
    SET @Skipped = (SELECT COUNT(*) FROM OPENJSON(@UnitsJson)) - @Accepted;

    BEGIN TRAN;
    /* a device the agent reports that the server has not seen yet is registered, so a new ATM needs no manual device setup */
    INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName)
    SELECT DISTINCT @AtmId, u.DeviceClass, u.LogicalName FROM @u u
    WHERE NOT EXISTS (SELECT 1 FROM core.ATMDevice d WITH (UPDLOCK, HOLDLOCK) WHERE d.AtmId = @AtmId AND d.DeviceClass = u.DeviceClass AND d.LogicalName = u.LogicalName);

    DECLARE @w TABLE (CassetteId INT NOT NULL PRIMARY KEY, NoteCount INT NOT NULL, Capacity INT NOT NULL, CashState TINYINT NOT NULL, Replenished BIT NOT NULL);

    /* update existing cassettes (older reports are ignored), recording the previous count to detect a replenishment */
    UPDATE c SET
        c.CassetteType = u.CassetteType, c.CurrencyCode = u.CurrencyCode, c.FaceValue = NULLIF(u.FaceValue, 0), c.NoteCount = u.NoteCount, c.Capacity = u.Capacity,
        c.HighThreshold = IIF(u.HighThreshold BETWEEN 1 AND u.Capacity, u.HighThreshold, u.Capacity),
        c.LowThreshold = IIF(u.LowThreshold >= 0 AND u.LowThreshold < IIF(u.HighThreshold BETWEEN 1 AND u.Capacity, u.HighThreshold, u.Capacity), u.LowThreshold, 0),
        c.CashState = u.CashState, c.DataQualityFlag = IIF(u.NoteCount > u.Capacity, 1, 0), c.ObservedUtc = @ObservedUtc, c.ModifiedUtc = SYSUTCDATETIME(),
        c.LastChangedUtc = IIF(u.NoteCount <> c.NoteCount, @ObservedUtc, c.LastChangedUtc)
    OUTPUT inserted.CassetteId, inserted.NoteCount, inserted.Capacity, inserted.CashState,
           CAST(IIF(inserted.NoteCount - deleted.NoteCount >= IIF(inserted.Capacity / 4 > 50, inserted.Capacity / 4, 50), 1, 0) AS BIT)
    INTO @w
    FROM core.CashCassette c
    JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId AND d.AtmId = @AtmId
    JOIN @u u ON u.DeviceClass = d.DeviceClass AND u.LogicalName = d.LogicalName AND u.UnitNumber = c.UnitNumber
    WHERE c.ObservedUtc <= @ObservedUtc;

    INSERT core.CashCassette (DeviceId, UnitNumber, CassetteType, CurrencyCode, FaceValue, NoteCount, Capacity, LowThreshold, HighThreshold, CashState, DataQualityFlag, LastChangedUtc, ObservedUtc)
    OUTPUT inserted.CassetteId, inserted.NoteCount, inserted.Capacity, inserted.CashState, CAST(0 AS BIT) INTO @w
    SELECT d.DeviceId, u.UnitNumber, u.CassetteType, u.CurrencyCode, NULLIF(u.FaceValue, 0), u.NoteCount, u.Capacity,
           IIF(u.LowThreshold >= 0 AND u.LowThreshold < IIF(u.HighThreshold BETWEEN 1 AND u.Capacity, u.HighThreshold, u.Capacity), u.LowThreshold, 0),
           IIF(u.HighThreshold BETWEEN 1 AND u.Capacity, u.HighThreshold, u.Capacity), u.CashState, IIF(u.NoteCount > u.Capacity, 1, 0), @ObservedUtc, @ObservedUtc
    FROM @u u JOIN core.ATMDevice d ON d.AtmId = @AtmId AND d.DeviceClass = u.DeviceClass AND d.LogicalName = u.LogicalName
    WHERE NOT EXISTS (SELECT 1 FROM core.CashCassette c WHERE c.DeviceId = d.DeviceId AND c.UnitNumber = u.UnitNumber);

    /* history: a point on change, on replenishment, and at least hourly */
    INSERT core.CashLevelHistory (ObservedUtc, CassetteId, AtmId, NoteCount, Capacity, CashState, Replenished)
    SELECT @ObservedUtc, w.CassetteId, @AtmId, w.NoteCount, w.Capacity, w.CashState, w.Replenished
    FROM @w w
    OUTER APPLY (SELECT TOP (1) h.NoteCount, h.ObservedUtc FROM core.CashLevelHistory h WHERE h.CassetteId = w.CassetteId ORDER BY h.ObservedUtc DESC) last
    WHERE last.ObservedUtc IS NULL
       OR (last.ObservedUtc < @ObservedUtc
           AND (w.Replenished = 1
                OR (last.NoteCount <> w.NoteCount AND last.ObservedUtc <= DATEADD(MINUTE, -10, @ObservedUtc))
                OR last.ObservedUtc <= DATEADD(HOUR, -1, @ObservedUtc)));
    COMMIT;
END
GO
IF DATABASE_PRINCIPAL_ID('atm360_ingest') IS NOT NULL GRANT EXECUTE ON OBJECT::core.usp_ReportCashLevels TO atm360_ingest;
GO
/* history reads for analytics go through the API role (SELECT on core is already granted by 07_Security.sql); alr.Alerts is readable by it too. */
PRINT 'Phase 14 applied.';
GO
