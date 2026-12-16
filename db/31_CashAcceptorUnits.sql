/*==============================================================================
 ATM360 | Phase S7 | 31_CashAcceptorUnits.sql
 Cash units of a cash-in module (CIM, device class 8 CashAcceptor), reported as snapshots.
 Why a separate table: core.CashCassette needs a capacity and thresholds (Capacity > 0, Low < High <= Capacity) and core.usp_ReportCashLevels accepts
 device classes 2 and 3 only, so a CIM unit sent to /ingest/cash is counted as "skipped". A CIM reports a logical unit number, a physical id, a count and a
 status; capacity and thresholds are often unknown. This table stores exactly what the agent reported and NULL for what it did not: nothing is guessed.
 Additive and re-runnable. Touches no existing table. Needs 01 (ref.CashState, ref.DeviceClass 8) and 03 (core.ATMDevice).
 No cash value is computed from NoteCount * Denomination here; no card, PIN, account or transaction data is stored.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
IF OBJECT_ID('core.CashAcceptorUnit') IS NULL
CREATE TABLE core.CashAcceptorUnit
(
    UnitId            INT IDENTITY(1,1) NOT NULL,
    DeviceId          INT           NOT NULL,
    LogicalUnitNumber SMALLINT      NOT NULL,
    PhysicalUnitId    NVARCHAR(32)  NULL,        -- as the service provider reports it (opaque text)
    UnitType          NVARCHAR(24)  NOT NULL CONSTRAINT DF_CashAcceptorUnit_Type DEFAULT (N'Unknown'),   -- CashIn, Recycle, Retract, Reject, Cassette, Unknown
    CurrencyCode      CHAR(3)       NULL,        -- NULL = not reported (for example a cash-in unit that holds mixed notes)
    Denomination      INT           NULL,
    NoteCount         INT           NULL,        -- NULL = the agent could not read a count
    Capacity          INT           NULL,        -- NULL = unknown; PercentFull is then NULL as well
    LowThreshold      INT           NULL,
    CashState         TINYINT       NOT NULL CONSTRAINT DF_CashAcceptorUnit_State DEFAULT (0),   -- ref.CashState; 0 = Unknown
    PercentFull       AS CAST(NoteCount * 100.0 / NULLIF(Capacity, 0) AS DECIMAL(6,1)) PERSISTED,
    ObservedUtc       DATETIME2(3)  NOT NULL,
    LastChangedUtc    DATETIME2(3)  NULL,
    ModifiedUtc       DATETIME2(3)  NOT NULL CONSTRAINT DF_CashAcceptorUnit_Modified DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_CashAcceptorUnit PRIMARY KEY CLUSTERED (UnitId),
    CONSTRAINT UQ_CashAcceptorUnit_Unit UNIQUE (DeviceId, LogicalUnitNumber),
    CONSTRAINT FK_CashAcceptorUnit_Device FOREIGN KEY (DeviceId) REFERENCES core.ATMDevice (DeviceId),
    CONSTRAINT FK_CashAcceptorUnit_State FOREIGN KEY (CashState) REFERENCES ref.CashState (Value),
    CONSTRAINT CK_CashAcceptorUnit_Count CHECK (NoteCount IS NULL OR NoteCount >= 0),
    CONSTRAINT CK_CashAcceptorUnit_Capacity CHECK (Capacity IS NULL OR Capacity > 0),
    CONSTRAINT CK_CashAcceptorUnit_Low CHECK (LowThreshold IS NULL OR LowThreshold >= 0),
    CONSTRAINT CK_CashAcceptorUnit_Denomination CHECK (Denomination IS NULL OR Denomination > 0),
    CONSTRAINT CK_CashAcceptorUnit_Currency CHECK (CurrencyCode IS NULL OR CurrencyCode LIKE '[A-Z][A-Z][A-Z]')
);
GO
/* one row when the count or the state changed, so the table stays small and a replay adds nothing */
IF OBJECT_ID('core.CashAcceptorUnitHistory') IS NULL
CREATE TABLE core.CashAcceptorUnitHistory
(
    HistoryId   BIGINT IDENTITY(1,1) NOT NULL,
    UnitId      INT          NOT NULL,
    AtmId       INT          NOT NULL,
    ObservedUtc DATETIME2(3) NOT NULL,
    NoteCount   INT          NULL,
    CashState   TINYINT      NOT NULL,
    CONSTRAINT PK_CashAcceptorUnitHistory PRIMARY KEY CLUSTERED (HistoryId),
    CONSTRAINT FK_CashAcceptorUnitHistory_Unit FOREIGN KEY (UnitId) REFERENCES core.CashAcceptorUnit (UnitId),
    CONSTRAINT FK_CashAcceptorUnitHistory_Atm FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CashAcceptorUnitHistory_Atm' AND object_id = OBJECT_ID('core.CashAcceptorUnitHistory'))
    CREATE NONCLUSTERED INDEX IX_CashAcceptorUnitHistory_Atm ON core.CashAcceptorUnitHistory (AtmId, ObservedUtc DESC);
GO

/* A snapshot is idempotent: replaying it changes nothing, and a report older than the stored one is ignored.
   The device must be a registered CashAcceptor of the ATM (the CIM service's DeviceId); an unknown device is skipped, never invented. */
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
IF DATABASE_PRINCIPAL_ID('atm360_ingest') IS NOT NULL GRANT EXECUTE ON OBJECT::core.usp_ReportCashAcceptorUnits TO atm360_ingest;
IF DATABASE_PRINCIPAL_ID('atm360_api') IS NOT NULL
BEGIN
    GRANT SELECT ON core.CashAcceptorUnit TO atm360_api;
    GRANT SELECT ON core.CashAcceptorUnitHistory TO atm360_api;
END
IF DATABASE_PRINCIPAL_ID('atm360_worker') IS NOT NULL
BEGIN
    GRANT SELECT ON core.CashAcceptorUnit TO atm360_worker;
    GRANT SELECT ON core.CashAcceptorUnitHistory TO atm360_worker;
END
GO
PRINT 'Phase S7 (cash acceptor units) applied.';
GO
