/*==============================================================================
 ATM360 | G-08 | Rollback_34_CashProvenance.sql
 Restores the two cash procedures to their 14_Analytics.sql / 31_CashAcceptorUnits.sql form and removes the Source columns (the provenance labels are lost).
 Switch the API to a release without G-08 first, or leave it: it answers 503 only when a client sends a source.
 NOT run anywhere yet.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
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
CREATE OR ALTER PROCEDURE core.usp_ReportCashAcceptorUnits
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
        DeviceId INT NOT NULL, LogicalUnitNumber SMALLINT NOT NULL, PhysicalUnitId NVARCHAR(32) NULL, UnitType NVARCHAR(24) NOT NULL, CurrencyCode CHAR(3) NULL,
        Denomination INT NULL, NoteCount INT NULL, Capacity INT NULL, LowThreshold INT NULL, CashState TINYINT NOT NULL, PRIMARY KEY (DeviceId, LogicalUnitNumber)
    );
    INSERT @u
    SELECT d.DeviceId, j.LogicalUnitNumber, j.PhysicalUnitId, ISNULL(j.UnitType, N'Unknown'), j.CurrencyCode, j.Denomination, j.NoteCount, j.Capacity, j.LowThreshold, j.CashState
    FROM OPENJSON(@UnitsJson) WITH
    (
        LogicalName NVARCHAR(64) '$.logicalName', LogicalUnitNumber SMALLINT '$.logicalUnitNumber', PhysicalUnitId NVARCHAR(32) '$.physicalUnitId', UnitType NVARCHAR(24) '$.unitType',
        CurrencyCode CHAR(3) '$.currency', Denomination INT '$.denomination', NoteCount INT '$.count', Capacity INT '$.capacity', LowThreshold INT '$.lowThreshold', CashState TINYINT '$.cashState'
    ) j
    JOIN core.ATMDevice d ON d.AtmId = @AtmId AND d.DeviceClass = 8 AND d.LogicalName = j.LogicalName
    WHERE (j.NoteCount IS NULL OR j.NoteCount >= 0) AND (j.Capacity IS NULL OR j.Capacity > 0) AND (j.LowThreshold IS NULL OR j.LowThreshold >= 0)
      AND (j.Denomination IS NULL OR j.Denomination > 0) AND (j.CurrencyCode IS NULL OR j.CurrencyCode LIKE '[A-Z][A-Z][A-Z]')
      AND j.CashState IN (SELECT Value FROM ref.CashState) AND j.LogicalUnitNumber IS NOT NULL;
    SET @Accepted = @@ROWCOUNT;
    SET @Skipped = (SELECT COUNT(*) FROM OPENJSON(@UnitsJson)) - @Accepted;

    BEGIN TRAN;
    DECLARE @w TABLE (UnitId INT NOT NULL PRIMARY KEY, NoteCount INT NULL, CashState TINYINT NOT NULL, Changed BIT NOT NULL);

    UPDATE c SET
        c.PhysicalUnitId = u.PhysicalUnitId, c.UnitType = u.UnitType, c.CurrencyCode = u.CurrencyCode, c.Denomination = u.Denomination, c.NoteCount = u.NoteCount,
        c.Capacity = u.Capacity, c.LowThreshold = u.LowThreshold, c.CashState = u.CashState, c.ObservedUtc = @ObservedUtc, c.ModifiedUtc = SYSUTCDATETIME(),
        c.LastChangedUtc = IIF(ISNULL(u.NoteCount, -1) <> ISNULL(c.NoteCount, -1) OR u.CashState <> c.CashState, @ObservedUtc, c.LastChangedUtc)
    OUTPUT inserted.UnitId, inserted.NoteCount, inserted.CashState,
           CAST(IIF(ISNULL(inserted.NoteCount, -1) <> ISNULL(deleted.NoteCount, -1) OR inserted.CashState <> deleted.CashState, 1, 0) AS BIT) INTO @w
    FROM core.CashAcceptorUnit c JOIN @u u ON u.DeviceId = c.DeviceId AND u.LogicalUnitNumber = c.LogicalUnitNumber
    WHERE c.ObservedUtc <= @ObservedUtc;

    INSERT core.CashAcceptorUnit (DeviceId, LogicalUnitNumber, PhysicalUnitId, UnitType, CurrencyCode, Denomination, NoteCount, Capacity, LowThreshold, CashState, ObservedUtc, LastChangedUtc)
    OUTPUT inserted.UnitId, inserted.NoteCount, inserted.CashState, CAST(1 AS BIT) INTO @w
    SELECT u.DeviceId, u.LogicalUnitNumber, u.PhysicalUnitId, u.UnitType, u.CurrencyCode, u.Denomination, u.NoteCount, u.Capacity, u.LowThreshold, u.CashState, @ObservedUtc, @ObservedUtc
    FROM @u u WHERE NOT EXISTS (SELECT 1 FROM core.CashAcceptorUnit c WHERE c.DeviceId = u.DeviceId AND c.LogicalUnitNumber = u.LogicalUnitNumber);

    INSERT core.CashAcceptorUnitHistory (UnitId, AtmId, ObservedUtc, NoteCount, CashState)
    SELECT w.UnitId, @AtmId, @ObservedUtc, w.NoteCount, w.CashState FROM @w w WHERE w.Changed = 1;
    COMMIT;
END
GO
IF OBJECT_ID('DF_CashCassette_Source', 'D') IS NOT NULL OR COL_LENGTH('core.CashCassette', 'Source') IS NOT NULL
BEGIN
    IF OBJECT_ID('CK_CashCassette_Source') IS NOT NULL ALTER TABLE core.CashCassette DROP CONSTRAINT CK_CashCassette_Source;
    IF OBJECT_ID('DF_CashCassette_Source') IS NOT NULL ALTER TABLE core.CashCassette DROP CONSTRAINT DF_CashCassette_Source;
    IF COL_LENGTH('core.CashCassette', 'Source') IS NOT NULL ALTER TABLE core.CashCassette DROP COLUMN Source;
END
GO
IF COL_LENGTH('core.CashLevelHistory', 'Source') IS NOT NULL
BEGIN
    IF OBJECT_ID('CK_CashLevelHistory_Source') IS NOT NULL ALTER TABLE core.CashLevelHistory DROP CONSTRAINT CK_CashLevelHistory_Source;
    IF OBJECT_ID('DF_CashLevelHistory_Source') IS NOT NULL ALTER TABLE core.CashLevelHistory DROP CONSTRAINT DF_CashLevelHistory_Source;
    ALTER TABLE core.CashLevelHistory DROP COLUMN Source;
END
GO
IF COL_LENGTH('core.CashAcceptorUnit', 'Source') IS NOT NULL
BEGIN
    IF OBJECT_ID('CK_CashAcceptorUnit_Source') IS NOT NULL ALTER TABLE core.CashAcceptorUnit DROP CONSTRAINT CK_CashAcceptorUnit_Source;
    IF OBJECT_ID('DF_CashAcceptorUnit_Source') IS NOT NULL ALTER TABLE core.CashAcceptorUnit DROP CONSTRAINT DF_CashAcceptorUnit_Source;
    ALTER TABLE core.CashAcceptorUnit DROP COLUMN Source;
END
GO
