/*==============================================================================
 ATM360 | Phase 3 | 04_Events_Alerts_Config_Audit.sql
 evt.HardwareEvents (partitioned, append-only), quarantine, archive,
 alr.Alerts / alr.AlertHistory (+ archives), cfg.Configuration (temporal),
 aud.AuditLog (partitioned, hash-chained).
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

/*============================================================ evt.HardwareEvents
  Phase 2 EventLog aggregate. Clustered key = (OccurredUtc, AtmId, AgentSequence):
    * time-leading  -> inserts append at the tail of the newest partition
    * it IS the idempotency key: a re-delivered event has identical values and
      fails with error 2627, which the ingestion writer treats as "already stored"
    * partition column is part of the unique key (SQL Server requirement)
  OccurredUtc is the agent-stamped, clock-offset-corrected event time; the
  ingestion layer quarantines events whose OccurredUtc is outside the accepted
  window instead of rewriting it, so the key stays deterministic across retries.
  No FKs to core.* on purpose (cost per row at 100s of rows/second); AtmId and
  DeviceId are validated against an in-memory cache at ingestion. */
CREATE TABLE evt.HardwareEvents
(
    OccurredUtc     DATETIME2(3)     NOT NULL,
    AtmId           INT              NOT NULL,
    AgentSequence   BIGINT           NOT NULL,
    EventId         UNIQUEIDENTIFIER NOT NULL,
    DeviceId        INT              NULL,
    VendorType      TINYINT          NOT NULL,   -- denormalized for vendor reporting without a join
    EventClass      TINYINT          NOT NULL,
    EventType       VARCHAR(64)      NOT NULL,   -- canonical type, e.g. CashLow, DoorOpened
    Severity        TINYINT          NOT NULL,
    DeviceState     TINYINT          NULL,       -- resulting device state when applicable
    DeviceTimeUtc   DATETIME2(3)     NOT NULL,   -- as reported by the device (raw)
    ReceivedUtc     DATETIME2(3)     NOT NULL,
    Replayed        BIT              NOT NULL CONSTRAINT DF_HwEvents_Replayed DEFAULT (0),
    CorrelationKey  VARCHAR(64)      NULL,
    Attributes      NVARCHAR(2000)   NULL,       -- allow-listed JSON; never card/PIN/key data
    CONSTRAINT PK_HardwareEvents PRIMARY KEY CLUSTERED (OccurredUtc, AtmId, AgentSequence)
        WITH (DATA_COMPRESSION = ROW) ON ps_MonthlyUtc (OccurredUtc),
    CONSTRAINT CK_HwEvents_Json CHECK (Attributes IS NULL OR ISJSON(Attributes) = 1),
    CONSTRAINT CK_HwEvents_Severity CHECK (Severity BETWEEN 1 AND 5)
);
GO

/* Events rejected by ingestion validation. Stores a hash and metadata only,
   never the raw payload (data minimisation). */
CREATE TABLE evt.QuarantinedEvents
(
    QuarantineId   BIGINT IDENTITY(1,1) NOT NULL,
    ReceivedUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_Quarantine_Received DEFAULT (SYSUTCDATETIME()),
    AtmId          INT           NULL,
    EventId        UNIQUEIDENTIFIER NULL,
    ReasonCode     VARCHAR(40)   NOT NULL,   -- e.g. TimeOutOfWindow, SchemaViolation, UnknownAtm, ForbiddenField
    Details        NVARCHAR(500) NULL,
    PayloadHash    BINARY(32)    NULL,
    PayloadLength  INT           NULL,
    CONSTRAINT PK_QuarantinedEvents PRIMARY KEY CLUSTERED (QuarantineId)
);
CREATE NONCLUSTERED INDEX IX_Quarantine_Received ON evt.QuarantinedEvents (ReceivedUtc) INCLUDE (ReasonCode);
GO

/* Archive: same columns, clustered columnstore, yearly partitions on FG_ARCHIVE.
   Rows arrive from usp_ApplyRetention (copy, verify, truncate source partition). */
CREATE TABLE evt.HardwareEvents_Archive
(
    OccurredUtc     DATETIME2(3)     NOT NULL,
    AtmId           INT              NOT NULL,
    AgentSequence   BIGINT           NOT NULL,
    EventId         UNIQUEIDENTIFIER NOT NULL,
    DeviceId        INT              NULL,
    VendorType      TINYINT          NOT NULL,
    EventClass      TINYINT          NOT NULL,
    EventType       VARCHAR(64)      NOT NULL,
    Severity        TINYINT          NOT NULL,
    DeviceState     TINYINT          NULL,
    DeviceTimeUtc   DATETIME2(3)     NOT NULL,
    ReceivedUtc     DATETIME2(3)     NOT NULL,
    Replayed        BIT              NOT NULL,
    CorrelationKey  VARCHAR(64)      NULL,
    Attributes      NVARCHAR(2000)   NULL
) ON ps_YearlyUtc (OccurredUtc);
GO
CREATE CLUSTERED COLUMNSTORE INDEX CCI_HardwareEvents_Archive
    ON evt.HardwareEvents_Archive ON ps_YearlyUtc (OccurredUtc);
GO

/*================================================================== alr.Alerts */
CREATE TABLE alr.Alerts
(
    AlertId            BIGINT IDENTITY(1,1) NOT NULL,
    AlertUid           UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_Alerts_Uid DEFAULT (NEWSEQUENTIALID()),
    AtmId              INT              NOT NULL,
    DeviceId           INT              NULL,
    AlertType          VARCHAR(64)      NOT NULL,
    Title              NVARCHAR(200)    NOT NULL,
    Severity           TINYINT          NOT NULL,
    State              TINYINT          NOT NULL CONSTRAINT DF_Alerts_State DEFAULT (1),
    CorrelationKey     VARCHAR(64)      NULL,
    OccurrenceCount    INT              NOT NULL CONSTRAINT DF_Alerts_Occ DEFAULT (1),
    FirstSeenUtc       DATETIME2(3)     NOT NULL,
    LastSeenUtc        DATETIME2(3)     NOT NULL,
    AcknowledgedUtc    DATETIME2(3)     NULL,
    AcknowledgedBy     NVARCHAR(128)    NULL,
    SuppressedUntilUtc DATETIME2(3)     NULL,
    ResolvedUtc        DATETIME2(3)     NULL,
    ResolutionReason   NVARCHAR(200)    NULL,
    CausedByEventId    UNIQUEIDENTIFIER NULL,   -- logical reference, no FK (partitioned fact table)
    CausedByOccurredUtc DATETIME2(3)    NULL,   -- lets readers seek the right partition
    Replayed           BIT              NOT NULL CONSTRAINT DF_Alerts_Replayed DEFAULT (0),
    CreatedUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_Alerts_Created DEFAULT (SYSUTCDATETIME()),
    RowVer             ROWVERSION       NOT NULL,
    CONSTRAINT PK_Alerts PRIMARY KEY CLUSTERED (AlertId),
    CONSTRAINT UQ_Alerts_Uid UNIQUE (AlertUid),
    CONSTRAINT FK_Alerts_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT FK_Alerts_Device FOREIGN KEY (DeviceId) REFERENCES core.ATMDevice (DeviceId),
    CONSTRAINT FK_Alerts_Severity FOREIGN KEY (Severity) REFERENCES ref.SeverityLevel (Value),
    CONSTRAINT FK_Alerts_State FOREIGN KEY (State) REFERENCES ref.AlertState (Value),
    CONSTRAINT CK_Alerts_Occurrence CHECK (OccurrenceCount >= 1),
    CONSTRAINT CK_Alerts_Times CHECK (LastSeenUtc >= FirstSeenUtc),
    CONSTRAINT CK_Alerts_Resolved CHECK (State < 4 OR (ResolvedUtc IS NOT NULL AND ResolutionReason IS NOT NULL)),
    CONSTRAINT CK_Alerts_Ack CHECK (State <> 2 OR (AcknowledgedUtc IS NOT NULL AND AcknowledgedBy IS NOT NULL))
);
GO
CREATE TABLE alr.AlertHistory
(
    AlertId     BIGINT        NOT NULL,
    HistoryId   BIGINT IDENTITY(1,1) NOT NULL,
    AtUtc       DATETIME2(3)  NOT NULL CONSTRAINT DF_AlertHistory_At DEFAULT (SYSUTCDATETIME()),
    Action      TINYINT       NOT NULL,
    Actor       NVARCHAR(128) NOT NULL,   -- user, or 'system:alert-engine'
    FromState   TINYINT       NULL,
    ToState     TINYINT       NOT NULL,
    Notes       NVARCHAR(400) NULL,
    CONSTRAINT PK_AlertHistory PRIMARY KEY CLUSTERED (AlertId, HistoryId),
    CONSTRAINT FK_AlertHistory_Alert FOREIGN KEY (AlertId) REFERENCES alr.Alerts (AlertId),
    CONSTRAINT FK_AlertHistory_Action FOREIGN KEY (Action) REFERENCES ref.AlertAction (Value),
    CONSTRAINT FK_AlertHistory_From FOREIGN KEY (FromState) REFERENCES ref.AlertState (Value),
    CONSTRAINT FK_AlertHistory_To FOREIGN KEY (ToState) REFERENCES ref.AlertState (Value)
);
GO
/* Archive copies (no identity, no FKs, no rowversion). Retained 7 years by default. */
CREATE TABLE alr.Alerts_Archive
(
    AlertId BIGINT NOT NULL, AlertUid UNIQUEIDENTIFIER NOT NULL, AtmId INT NOT NULL, DeviceId INT NULL,
    AlertType VARCHAR(64) NOT NULL, Title NVARCHAR(200) NOT NULL, Severity TINYINT NOT NULL, State TINYINT NOT NULL,
    CorrelationKey VARCHAR(64) NULL, OccurrenceCount INT NOT NULL, FirstSeenUtc DATETIME2(3) NOT NULL,
    LastSeenUtc DATETIME2(3) NOT NULL, AcknowledgedUtc DATETIME2(3) NULL, AcknowledgedBy NVARCHAR(128) NULL,
    SuppressedUntilUtc DATETIME2(3) NULL, ResolvedUtc DATETIME2(3) NULL, ResolutionReason NVARCHAR(200) NULL,
    CausedByEventId UNIQUEIDENTIFIER NULL, CausedByOccurredUtc DATETIME2(3) NULL, Replayed BIT NOT NULL,
    CreatedUtc DATETIME2(3) NOT NULL, ArchivedUtc DATETIME2(3) NOT NULL CONSTRAINT DF_AlertsArch_At DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_Alerts_Archive PRIMARY KEY CLUSTERED (AlertId) WITH (DATA_COMPRESSION = PAGE) ON FG_ARCHIVE
) ON FG_ARCHIVE;
GO
CREATE TABLE alr.AlertHistory_Archive
(
    AlertId BIGINT NOT NULL, HistoryId BIGINT NOT NULL, AtUtc DATETIME2(3) NOT NULL, Action TINYINT NOT NULL,
    Actor NVARCHAR(128) NOT NULL, FromState TINYINT NULL, ToState TINYINT NOT NULL, Notes NVARCHAR(400) NULL,
    CONSTRAINT PK_AlertHistory_Archive PRIMARY KEY CLUSTERED (AlertId, HistoryId) WITH (DATA_COMPRESSION = PAGE) ON FG_ARCHIVE
) ON FG_ARCHIVE;
GO

/*============================================================== cfg.Configuration
  System-versioned (temporal): every change keeps the previous row in
  cfg.ConfigurationHistory, giving a free, tamper-resistant change trail that
  complements aud.AuditLog. SECRETS ARE NEVER STORED HERE (credentials live in the
  enterprise vault / DPAPI store; see Phase 1 section 10). */
CREATE TABLE cfg.Configuration
(
    ConfigId       INT IDENTITY(1,1) NOT NULL,
    Scope          VARCHAR(16)   NOT NULL,   -- Global | Vendor | Region | Atm
    ScopeId        INT           NULL,       -- VendorId / AtmId; NULL for Global; Region uses ScopeKey
    ScopeKey       NVARCHAR(100) NULL,       -- region name when Scope = Region
    ConfigKey      VARCHAR(100)  NOT NULL,
    ConfigValue    NVARCHAR(2000) NOT NULL,
    ValueType      VARCHAR(10)   NOT NULL,   -- int | decimal | bool | string | json
    Description    NVARCHAR(400) NULL,
    ModifiedBy     NVARCHAR(128) NOT NULL CONSTRAINT DF_Config_By DEFAULT (SUSER_SNAME()),
    ValidFromUtc   DATETIME2(3) GENERATED ALWAYS AS ROW START NOT NULL,
    ValidToUtc     DATETIME2(3) GENERATED ALWAYS AS ROW END   NOT NULL,
    PERIOD FOR SYSTEM_TIME (ValidFromUtc, ValidToUtc),
    CONSTRAINT PK_Configuration PRIMARY KEY CLUSTERED (ConfigId),
    CONSTRAINT UQ_Configuration_Key UNIQUE (Scope, ScopeId, ScopeKey, ConfigKey),
    CONSTRAINT CK_Configuration_Scope CHECK (Scope IN ('Global','Vendor','Region','Atm')),
    CONSTRAINT CK_Configuration_Type CHECK (ValueType IN ('int','decimal','bool','string','json')),
    CONSTRAINT CK_Configuration_ScopeShape CHECK
        ((Scope = 'Global' AND ScopeId IS NULL AND ScopeKey IS NULL)
      OR (Scope IN ('Vendor','Atm') AND ScopeId IS NOT NULL AND ScopeKey IS NULL)
      OR (Scope = 'Region' AND ScopeId IS NULL AND ScopeKey IS NOT NULL)),
    CONSTRAINT CK_Configuration_Json CHECK (ValueType <> 'json' OR ISJSON(ConfigValue) = 1)
) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = cfg.ConfigurationHistory, DATA_CONSISTENCY_CHECK = ON));
GO

/*==================================================================== aud.AuditLog
  Tamper-evident: each row stores the SHA-256 of its own content plus the
  previous row's hash (hash chain). Written ONLY through aud.usp_AppendAuditLog.
  Application roles are DENIED direct INSERT/UPDATE/DELETE (script 07). */
CREATE SEQUENCE aud.AuditIdSeq AS BIGINT START WITH 1 INCREMENT BY 1 CACHE 1000;
GO
CREATE TABLE aud.AuditLog
(
    OccurredUtc    DATETIME2(3)     NOT NULL,
    AuditId        BIGINT           NOT NULL,
    ActorType      VARCHAR(16)      NOT NULL,   -- User | Service | Agent | System
    Actor          NVARCHAR(128)    NOT NULL,
    Action         VARCHAR(64)      NOT NULL,   -- e.g. Login, AlertAcknowledged, ConfigChanged, AgentEnrolled
    EntityType     VARCHAR(64)      NOT NULL,
    EntityId       VARCHAR(64)      NULL,
    SourceIp       VARCHAR(45)      NULL,
    CorrelationId  UNIQUEIDENTIFIER NULL,
    Details        NVARCHAR(2000)   NULL,       -- JSON, no secrets, no cardholder data
    PreviousHash   BINARY(32)       NOT NULL,
    RowHash        BINARY(32)       NOT NULL,
    CONSTRAINT PK_AuditLog PRIMARY KEY CLUSTERED (OccurredUtc, AuditId)
        WITH (DATA_COMPRESSION = PAGE) ON ps_MonthlyUtc (OccurredUtc),
    CONSTRAINT CK_AuditLog_Json CHECK (Details IS NULL OR ISJSON(Details) = 1),
    CONSTRAINT CK_AuditLog_Actor CHECK (ActorType IN ('User','Service','Agent','System'))
);
GO
CREATE TABLE aud.AuditChainHead
(
    ChainId      TINYINT NOT NULL CONSTRAINT PK_AuditChainHead PRIMARY KEY CONSTRAINT CK_AuditChainHead CHECK (ChainId = 1),
    LastAuditId  BIGINT  NOT NULL,
    LastHash     BINARY(32) NOT NULL
);
INSERT aud.AuditChainHead (ChainId, LastAuditId, LastHash) VALUES (1, 0, 0x0000000000000000000000000000000000000000000000000000000000000000);
GO
