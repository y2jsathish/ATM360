/*==============================================================================
 ATM360 | Phase 3 | 03_Core_Tables.sql
 Current-state and inventory tables (aggregate: ATM) plus time-series tables
 for cash, health and heartbeat history.

 Key strategy
   * Surrogate INT IDENTITY keys (narrow, ever-increasing) for inventory tables;
     a GUID "Uid" column carries the Phase 2 domain identity for API/exports.
   * UTC datetime2(3) everywhere. rowversion for optimistic concurrency.
   * Enumerations are TINYINT with foreign keys to ref.* (small tables, cheap).
   * NO foreign keys from high-volume fact tables (evt.HardwareEvents) to
     inventory: integrity is enforced at ingestion; see design doc section 3.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

/*---------------------------------------------------------------- ATMVendor */
CREATE TABLE core.ATMVendor
(
    VendorId             INT IDENTITY(1,1) NOT NULL,
    VendorType           TINYINT           NOT NULL,
    Name                 NVARCHAR(100)     NOT NULL,
    ProfileVersion       VARCHAR(20)       NOT NULL,
    SupportedXfsVersions VARCHAR(100)      NOT NULL CONSTRAINT DF_ATMVendor_Xfs DEFAULT (''),
    IsActive             BIT               NOT NULL CONSTRAINT DF_ATMVendor_Active DEFAULT (1),
    CreatedUtc           DATETIME2(3)      NOT NULL CONSTRAINT DF_ATMVendor_Created DEFAULT (SYSUTCDATETIME()),
    ModifiedUtc          DATETIME2(3)      NOT NULL CONSTRAINT DF_ATMVendor_Modified DEFAULT (SYSUTCDATETIME()),
    RowVer               ROWVERSION        NOT NULL,
    CONSTRAINT PK_ATMVendor PRIMARY KEY CLUSTERED (VendorId),
    CONSTRAINT FK_ATMVendor_VendorType FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_ATMVendor_Profile CHECK (ProfileVersion LIKE '[0-9]%.[0-9]%.[0-9]%')
);
-- at most one ACTIVE vendor row per vendor type (Phase 2 invariant)
CREATE UNIQUE NONCLUSTERED INDEX UQ_ATMVendor_ActiveType
    ON core.ATMVendor (VendorType) WHERE IsActive = 1;
GO

/*------------------------------------------------------------------------ ATM
  ATMStatus (Phase 2 owned entity, 1:1) is stored inline: Connectivity,
  Operational, StatusReason, StatusSinceUtc and the maintenance window. */
CREATE TABLE core.ATM
(
    AtmId                INT IDENTITY(1,1) NOT NULL,
    AtmUid               UNIQUEIDENTIFIER  NOT NULL CONSTRAINT DF_ATM_Uid DEFAULT (NEWSEQUENTIALID()),
    TerminalId           NVARCHAR(32)      NOT NULL,
    VendorId             INT               NOT NULL,
    Model                NVARCHAR(100)     NOT NULL CONSTRAINT DF_ATM_Model DEFAULT (N''),
    Branch               NVARCHAR(100)     NULL,
    City                 NVARCHAR(100)     NULL,
    Region               NVARCHAR(100)     NOT NULL CONSTRAINT DF_ATM_Region DEFAULT (N'Unassigned'),
    Country              CHAR(2)           NULL,
    Latitude             DECIMAL(9,6)      NULL,
    Longitude            DECIMAL(9,6)      NULL,
    SiteCriticality      TINYINT           NOT NULL CONSTRAINT DF_ATM_Crit DEFAULT (0),
    OperatingSystem      NVARCHAR(100)     NULL,
    XfsVersion           VARCHAR(16)       NULL,
    AgentVersion         VARCHAR(32)       NULL,
    CellKey              SMALLINT          NOT NULL CONSTRAINT DF_ATM_Cell DEFAULT (0),
    Connectivity         TINYINT           NOT NULL CONSTRAINT DF_ATM_Conn DEFAULT (0),
    Operational          TINYINT           NOT NULL CONSTRAINT DF_ATM_Oper DEFAULT (0),
    StatusReason         NVARCHAR(200)     NULL,
    StatusSinceUtc       DATETIME2(3)      NOT NULL CONSTRAINT DF_ATM_StatusSince DEFAULT (SYSUTCDATETIME()),
    MaintenanceStartUtc  DATETIME2(3)      NULL,
    MaintenanceEndUtc    DATETIME2(3)      NULL,
    MaintenanceReason    NVARCHAR(200)     NULL,
    MaintenanceReference NVARCHAR(100)     NULL,
    IsActive             BIT               NOT NULL CONSTRAINT DF_ATM_Active DEFAULT (1),
    CreatedUtc           DATETIME2(3)      NOT NULL CONSTRAINT DF_ATM_Created DEFAULT (SYSUTCDATETIME()),
    ModifiedUtc          DATETIME2(3)      NOT NULL CONSTRAINT DF_ATM_Modified DEFAULT (SYSUTCDATETIME()),
    RowVer               ROWVERSION        NOT NULL,
    CONSTRAINT PK_ATM PRIMARY KEY CLUSTERED (AtmId),
    CONSTRAINT UQ_ATM_Uid UNIQUE (AtmUid),
    CONSTRAINT UQ_ATM_TerminalId UNIQUE (TerminalId),
    CONSTRAINT FK_ATM_Vendor FOREIGN KEY (VendorId) REFERENCES core.ATMVendor (VendorId),
    CONSTRAINT FK_ATM_Criticality FOREIGN KEY (SiteCriticality) REFERENCES ref.SiteCriticality (Value),
    CONSTRAINT FK_ATM_Connectivity FOREIGN KEY (Connectivity) REFERENCES ref.ConnectivityState (Value),
    CONSTRAINT FK_ATM_Operational FOREIGN KEY (Operational) REFERENCES ref.OperationalState (Value),
    CONSTRAINT CK_ATM_Latitude  CHECK (Latitude  IS NULL OR Latitude  BETWEEN -90  AND 90),
    CONSTRAINT CK_ATM_Longitude CHECK (Longitude IS NULL OR Longitude BETWEEN -180 AND 180),
    CONSTRAINT CK_ATM_Maintenance CHECK
        ((MaintenanceStartUtc IS NULL AND MaintenanceEndUtc IS NULL)
      OR (MaintenanceStartUtc IS NOT NULL AND MaintenanceEndUtc IS NOT NULL AND MaintenanceEndUtc > MaintenanceStartUtc))
);
GO

/*------------------------------------------------------------------ ATMDevice */
CREATE TABLE core.ATMDevice
(
    DeviceId         INT IDENTITY(1,1) NOT NULL,
    DeviceUid        UNIQUEIDENTIFIER  NOT NULL CONSTRAINT DF_ATMDevice_Uid DEFAULT (NEWSEQUENTIALID()),
    AtmId            INT               NOT NULL,
    DeviceClass      TINYINT           NOT NULL,
    LogicalName      NVARCHAR(64)      NOT NULL,   -- XFS logical service name
    Manufacturer     NVARCHAR(100)     NULL,
    Model            NVARCHAR(100)     NULL,
    SerialNumber     NVARCHAR(100)     NULL,
    FirmwareVersion  NVARCHAR(64)      NULL,
    CapabilitiesJson NVARCHAR(2000)    NOT NULL CONSTRAINT DF_ATMDevice_Caps DEFAULT (N'{}'),
    IsActive         BIT               NOT NULL CONSTRAINT DF_ATMDevice_Active DEFAULT (1),
    CreatedUtc       DATETIME2(3)      NOT NULL CONSTRAINT DF_ATMDevice_Created DEFAULT (SYSUTCDATETIME()),
    ModifiedUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_ATMDevice_Modified DEFAULT (SYSUTCDATETIME()),
    RowVer           ROWVERSION        NOT NULL,
    CONSTRAINT PK_ATMDevice PRIMARY KEY CLUSTERED (DeviceId),
    CONSTRAINT UQ_ATMDevice_Uid UNIQUE (DeviceUid),
    CONSTRAINT UQ_ATMDevice_Logical UNIQUE (AtmId, DeviceClass, LogicalName),
    CONSTRAINT FK_ATMDevice_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT FK_ATMDevice_Class FOREIGN KEY (DeviceClass) REFERENCES ref.DeviceClass (Value),
    CONSTRAINT CK_ATMDevice_Caps CHECK (ISJSON(CapabilitiesJson) = 1)
);
GO

/*---------------------------------------------------------------- DeviceStatus
  Latest observed snapshot (1:1 with device). Class-specific values that
  monitoring queries filter on are explicit nullable columns (NULL = not
  applicable or not supported - never a default "OK"). Everything else goes
  in DetailJson. */
CREATE TABLE core.DeviceStatus
(
    DeviceId          INT           NOT NULL,
    State             TINYINT       NOT NULL CONSTRAINT DF_DeviceStatus_State DEFAULT (0),
    Alarm             TINYINT       NOT NULL CONSTRAINT DF_DeviceStatus_Alarm DEFAULT (0),
    VendorDetail      NVARCHAR(200) NULL,
    RawXfsStatusCode  INT           NULL,
    PaperState        TINYINT       NULL,   -- ReceiptPrinter: 0 Unknown,1 Ok,2 Low,3 Out,4 Jammed
    TonerState        TINYINT       NULL,   -- ReceiptPrinter: 0 Unknown,1 Ok,2 Low,3 Out
    TamperActive      BIT           NULL,   -- SIU
    AnyDoorOpen       BIT           NULL,   -- SIU
    SafeOpen          BIT           NULL,   -- SIU / CashDispenser safe door
    DetailJson        NVARCHAR(2000) NULL,  -- retain bin, shutter, sensors, doors, ...
    ObservedUtc       DATETIME2(3)  NOT NULL,
    ReceivedUtc       DATETIME2(3)  NOT NULL,
    RowVer            ROWVERSION    NOT NULL,
    CONSTRAINT PK_DeviceStatus PRIMARY KEY CLUSTERED (DeviceId),
    CONSTRAINT FK_DeviceStatus_Device FOREIGN KEY (DeviceId) REFERENCES core.ATMDevice (DeviceId),
    CONSTRAINT FK_DeviceStatus_State FOREIGN KEY (State) REFERENCES ref.DeviceState (Value),
    CONSTRAINT FK_DeviceStatus_Alarm FOREIGN KEY (Alarm) REFERENCES ref.AlarmState (Value),
    CONSTRAINT CK_DeviceStatus_Json CHECK (DetailJson IS NULL OR ISJSON(DetailJson) = 1),
    CONSTRAINT CK_DeviceStatus_Skew CHECK (ObservedUtc <= DATEADD(MINUTE, 5, ReceivedUtc))
);
GO

/*------------------------------------------------------------------ CashCassette */
CREATE TABLE core.CashCassette
(
    CassetteId       INT IDENTITY(1,1) NOT NULL,
    CassetteUid      UNIQUEIDENTIFIER  NOT NULL CONSTRAINT DF_Cassette_Uid DEFAULT (NEWSEQUENTIALID()),
    DeviceId         INT               NOT NULL,
    UnitNumber       SMALLINT          NOT NULL,
    CassetteType     TINYINT           NOT NULL,
    CurrencyCode     CHAR(3)           NULL,
    FaceValue        INT               NULL,
    NoteCount        INT               NOT NULL CONSTRAINT DF_Cassette_Count DEFAULT (0),
    Capacity         INT               NOT NULL,
    LowThreshold     INT               NOT NULL,
    HighThreshold    INT               NOT NULL,
    CashState        TINYINT           NOT NULL CONSTRAINT DF_Cassette_State DEFAULT (0),
    VendorStatusCode INT               NULL,
    DataQualityFlag  BIT               NOT NULL CONSTRAINT DF_Cassette_DQ DEFAULT (0), -- vendor status vs computed level disagree, or count > capacity
    PercentFull      AS CAST(NoteCount * 100.0 / NULLIF(Capacity, 0) AS DECIMAL(6,1)) PERSISTED,
    LastChangedUtc   DATETIME2(3)      NULL,   -- last replenishment/level change
    ObservedUtc      DATETIME2(3)      NOT NULL,
    ModifiedUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_Cassette_Modified DEFAULT (SYSUTCDATETIME()),
    RowVer           ROWVERSION        NOT NULL,
    CONSTRAINT PK_CashCassette PRIMARY KEY CLUSTERED (CassetteId),
    CONSTRAINT UQ_CashCassette_Uid UNIQUE (CassetteUid),
    CONSTRAINT UQ_CashCassette_Unit UNIQUE (DeviceId, UnitNumber),
    CONSTRAINT FK_CashCassette_Device FOREIGN KEY (DeviceId) REFERENCES core.ATMDevice (DeviceId),
    CONSTRAINT FK_CashCassette_Type FOREIGN KEY (CassetteType) REFERENCES ref.CassetteType (Value),
    CONSTRAINT FK_CashCassette_State FOREIGN KEY (CashState) REFERENCES ref.CashState (Value),
    CONSTRAINT CK_CashCassette_Count CHECK (NoteCount >= 0),
    CONSTRAINT CK_CashCassette_Capacity CHECK (Capacity > 0),
    CONSTRAINT CK_CashCassette_Thresholds CHECK (LowThreshold >= 0 AND LowThreshold < HighThreshold AND HighThreshold <= Capacity),
    CONSTRAINT CK_CashCassette_Currency CHECK (CurrencyCode IS NULL OR CurrencyCode LIKE '[A-Z][A-Z][A-Z]')
);
GO

/*---------------------------------------------------------------- ATMHealth (current) */
CREATE TABLE core.ATMHealth
(
    AtmId            INT         NOT NULL,
    OverallScore     TINYINT     NULL,       -- NULL = no valid inputs (HealthState Unknown)
    HealthState      TINYINT     NOT NULL CONSTRAINT DF_ATMHealth_State DEFAULT (0),
    DeviceScore      TINYINT     NULL,       -- component NULL = excluded (not supported / no data)
    CashScore        TINYINT     NULL,
    NetworkScore     TINYINT     NULL,
    ServiceScore     TINYINT     NULL,
    OsScore          TINYINT     NULL,
    SecurityScore    TINYINT     NULL,
    AlgorithmVersion VARCHAR(16) NOT NULL,
    CalculatedUtc    DATETIME2(3) NOT NULL,
    RowVer           ROWVERSION  NOT NULL,
    CONSTRAINT PK_ATMHealth PRIMARY KEY CLUSTERED (AtmId),
    CONSTRAINT FK_ATMHealth_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT FK_ATMHealth_State FOREIGN KEY (HealthState) REFERENCES ref.HealthState (Value),
    CONSTRAINT CK_ATMHealth_Range CHECK (
        (OverallScore  IS NULL OR OverallScore  BETWEEN 0 AND 100) AND
        (DeviceScore   IS NULL OR DeviceScore   BETWEEN 0 AND 100) AND
        (CashScore     IS NULL OR CashScore     BETWEEN 0 AND 100) AND
        (NetworkScore  IS NULL OR NetworkScore  BETWEEN 0 AND 100) AND
        (ServiceScore  IS NULL OR ServiceScore  BETWEEN 0 AND 100) AND
        (OsScore       IS NULL OR OsScore       BETWEEN 0 AND 100) AND
        (SecurityScore IS NULL OR SecurityScore BETWEEN 0 AND 100))
);
GO

/*---------------------------------------------------------------- Heartbeat (latest per ATM)
  Hot, tiny, upserted every ~30 s per ATM. Never one row per beat. */
CREATE TABLE core.Heartbeat
(
    AtmId               INT              NOT NULL,
    LastSeenUtc         DATETIME2(3)     NOT NULL,
    LastAgentSequence   BIGINT           NOT NULL,
    SessionId           UNIQUEIDENTIFIER NULL,
    NodeName            NVARCHAR(64)     NULL,   -- ingestion node that holds the connection
    AgentUptimeSeconds  BIGINT           NULL,
    BufferedEventCount  INT              NULL,   -- agent outbox depth
    ClockOffsetMs       INT              NULL,   -- agent clock minus server clock
    CONSTRAINT PK_Heartbeat PRIMARY KEY CLUSTERED (AtmId),
    CONSTRAINT FK_Heartbeat_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId)
);
GO

/*---------------------------------------------------------------- time-series tables (monthly partitions) */
CREATE TABLE core.HeartbeatSample
(
    SampledUtc          DATETIME2(3) NOT NULL,
    AtmId               INT          NOT NULL,
    BufferedEventCount  INT          NULL,
    ClockOffsetMs       INT          NULL,
    CONSTRAINT PK_HeartbeatSample PRIMARY KEY CLUSTERED (SampledUtc, AtmId)
        WITH (DATA_COMPRESSION = PAGE) ON ps_MonthlyUtc (SampledUtc)
);
GO
CREATE TABLE core.CashLevelHistory
(
    ObservedUtc   DATETIME2(3) NOT NULL,
    CassetteId    INT          NOT NULL,
    AtmId         INT          NOT NULL,
    NoteCount     INT          NOT NULL,
    Capacity      INT          NOT NULL,
    CashState     TINYINT      NOT NULL,
    Replenished   BIT          NOT NULL CONSTRAINT DF_CashHist_Repl DEFAULT (0),
    CONSTRAINT PK_CashLevelHistory PRIMARY KEY CLUSTERED (ObservedUtc, CassetteId)
        WITH (DATA_COMPRESSION = PAGE) ON ps_MonthlyUtc (ObservedUtc)
);
GO
CREATE TABLE core.ATMHealthHistory
(
    CalculatedUtc    DATETIME2(3) NOT NULL,
    AtmId            INT          NOT NULL,
    OverallScore     TINYINT      NULL,
    HealthState      TINYINT      NOT NULL,
    DeviceScore      TINYINT      NULL,
    CashScore        TINYINT      NULL,
    NetworkScore     TINYINT      NULL,
    ServiceScore     TINYINT      NULL,
    OsScore          TINYINT      NULL,
    SecurityScore    TINYINT      NULL,
    AlgorithmVersion VARCHAR(16)  NOT NULL,
    CONSTRAINT PK_ATMHealthHistory PRIMARY KEY CLUSTERED (CalculatedUtc, AtmId)
        WITH (DATA_COMPRESSION = PAGE) ON ps_MonthlyUtc (CalculatedUtc)
);
GO
