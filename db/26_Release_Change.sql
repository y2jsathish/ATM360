/*==============================================================================
 ATM360 | Phase 18I/18N | 26_Release_Change.sql
 Change requests, freeze windows, and release plans with rings.
 Additive; run after 25_Provisioning.sql. Re-runnable.

 These tables record plans, approvals and people's confirmations. Nothing here
 installs or changes anything on a terminal. Rows are never deleted and the
 history table is append-only.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.ChangeRequest') IS NULL
CREATE TABLE fleet.ChangeRequest
(
    ChangeId        BIGINT IDENTITY(1,1) NOT NULL,   -- shown as CHG-nnnnnn; also the keyset paging cursor
    ChangeUid       UNIQUEIDENTIFIER NOT NULL,
    Title           NVARCHAR(120)    NOT NULL,
    Description     NVARCHAR(1000)   NULL,
    Type            TINYINT          NOT NULL,       -- 1 Standard, 2 Normal, 3 Emergency
    Risk            TINYINT          NOT NULL,       -- 1 Low, 2 Medium, 3 High
    BankCode        NVARCHAR(20)     NOT NULL,
    RegionCode      NVARCHAR(50)     NULL,
    VendorType      TINYINT          NULL,
    PlannedStartUtc DATETIME2(3)     NOT NULL,
    PlannedEndUtc   DATETIME2(3)     NOT NULL,
    State           TINYINT          NOT NULL CONSTRAINT DF_fleet_Chg_State DEFAULT (1),   -- 1 Draft, 2 Submitted, 3 Approved, 4 Rejected, 5 Implemented, 6 Failed, 7 Cancelled
    RequestedBy     NVARCHAR(128)    NOT NULL,
    CreatedUtc      DATETIME2(3)     NOT NULL,
    SubmittedUtc    DATETIME2(3)     NULL,
    DecidedBy       NVARCHAR(128)    NULL,
    DecidedUtc      DATETIME2(3)     NULL,
    DecisionNote    NVARCHAR(300)    NULL,
    OverridesFreeze BIT              NOT NULL CONSTRAINT DF_fleet_Chg_Override DEFAULT (0),
    ClosedBy        NVARCHAR(128)    NULL,
    ClosedUtc       DATETIME2(3)     NULL,
    CloseNote       NVARCHAR(300)    NULL,
    Revision        BIGINT           NOT NULL CONSTRAINT DF_fleet_Chg_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_ChangeRequest PRIMARY KEY CLUSTERED (ChangeId),
    CONSTRAINT UQ_fleet_ChangeRequest_Uid UNIQUE (ChangeUid),
    CONSTRAINT FK_fleet_Chg_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_Chg_Type CHECK (Type BETWEEN 1 AND 3),
    CONSTRAINT CK_fleet_Chg_Risk CHECK (Risk BETWEEN 1 AND 3),
    CONSTRAINT CK_fleet_Chg_State CHECK (State BETWEEN 1 AND 7),
    CONSTRAINT CK_fleet_Chg_Window CHECK (PlannedEndUtc > PlannedStartUtc),
    CONSTRAINT CK_fleet_Chg_Decider CHECK (DecidedBy IS NULL OR DecidedBy <> RequestedBy)   -- decided by someone other than the requester
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Chg_Scope' AND object_id = OBJECT_ID('fleet.ChangeRequest'))
    CREATE NONCLUSTERED INDEX IX_fleet_Chg_Scope ON fleet.ChangeRequest (BankCode, RegionCode, State);
GO

IF OBJECT_ID('fleet.FreezeWindow') IS NULL
CREATE TABLE fleet.FreezeWindow
(
    FreezeId     BIGINT IDENTITY(1,1) NOT NULL,
    FreezeUid    UNIQUEIDENTIFIER NOT NULL,
    Name         NVARCHAR(100)    NOT NULL,
    BankCode     NVARCHAR(20)     NULL,            -- null means every bank
    RegionCode   NVARCHAR(50)     NULL,            -- null means the whole bank
    StartUtc     DATETIME2(3)     NOT NULL,
    EndUtc       DATETIME2(3)     NOT NULL,
    Reason       NVARCHAR(300)    NOT NULL,
    CreatedBy    NVARCHAR(128)    NOT NULL,
    CreatedUtc   DATETIME2(3)     NOT NULL,
    CancelledBy  NVARCHAR(128)    NULL,
    CancelledUtc DATETIME2(3)     NULL,
    Revision     BIGINT           NOT NULL CONSTRAINT DF_fleet_Freeze_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_FreezeWindow PRIMARY KEY CLUSTERED (FreezeId),
    CONSTRAINT UQ_fleet_FreezeWindow_Uid UNIQUE (FreezeUid),
    CONSTRAINT CK_fleet_Freeze_Window CHECK (EndUtc > StartUtc),
    CONSTRAINT CK_fleet_Freeze_Region CHECK (RegionCode IS NULL OR BankCode IS NOT NULL)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Freeze_End' AND object_id = OBJECT_ID('fleet.FreezeWindow'))
    CREATE NONCLUSTERED INDEX IX_fleet_Freeze_End ON fleet.FreezeWindow (EndUtc) INCLUDE (StartUtc, BankCode, RegionCode, CancelledBy);
GO

IF OBJECT_ID('fleet.Release') IS NULL
CREATE TABLE fleet.Release
(
    ReleaseId   BIGINT IDENTITY(1,1) NOT NULL,
    ReleaseUid  UNIQUEIDENTIFIER NOT NULL,
    Name        NVARCHAR(100)    NOT NULL,
    Version     NVARCHAR(40)     NOT NULL,
    Description NVARCHAR(1000)   NULL,
    BankCode    NVARCHAR(20)     NOT NULL,
    RegionCode  NVARCHAR(50)     NULL,
    VendorType  TINYINT          NULL,
    ChangeUid   UNIQUEIDENTIFIER NOT NULL,
    State       TINYINT          NOT NULL CONSTRAINT DF_fleet_Rel_State DEFAULT (1),   -- 1 Draft, 2 Approved, 3 InProgress, 4 Completed, 5 Halted, 6 Cancelled
    CreatedBy   NVARCHAR(128)    NOT NULL,
    CreatedUtc  DATETIME2(3)     NOT NULL,
    ApprovedBy  NVARCHAR(128)    NULL,
    ApprovedUtc DATETIME2(3)     NULL,
    CloseNote   NVARCHAR(300)    NULL,
    Revision    BIGINT           NOT NULL CONSTRAINT DF_fleet_Rel_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_Release PRIMARY KEY CLUSTERED (ReleaseId),
    CONSTRAINT UQ_fleet_Release_Uid UNIQUE (ReleaseUid),
    CONSTRAINT FK_fleet_Rel_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT FK_fleet_Rel_Change FOREIGN KEY (ChangeUid) REFERENCES fleet.ChangeRequest (ChangeUid),
    CONSTRAINT CK_fleet_Rel_State CHECK (State BETWEEN 1 AND 6),
    CONSTRAINT CK_fleet_Rel_Approver CHECK (ApprovedBy IS NULL OR ApprovedBy <> CreatedBy)   -- approved by someone other than the creator
);
/* A name and version is unique per bank unless the release was cancelled. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_fleet_Rel_Version' AND object_id = OBJECT_ID('fleet.Release'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_fleet_Rel_Version ON fleet.Release (BankCode, Name, Version) WHERE State <> 6;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Rel_Scope' AND object_id = OBJECT_ID('fleet.Release'))
    CREATE NONCLUSTERED INDEX IX_fleet_Rel_Scope ON fleet.Release (BankCode, RegionCode, State);
GO

/* Items are written once with the release. */
IF OBJECT_ID('fleet.ReleaseItem') IS NULL
CREATE TABLE fleet.ReleaseItem
(
    ReleaseId   BIGINT        NOT NULL,
    ItemNo      SMALLINT      NOT NULL,
    Kind        TINYINT       NOT NULL,   -- 1 Firmware, 2 Baseline, 3 Other
    Reference   NVARCHAR(200) NOT NULL,
    Description NVARCHAR(300) NOT NULL,
    CONSTRAINT PK_fleet_ReleaseItem PRIMARY KEY CLUSTERED (ReleaseId, ItemNo),
    CONSTRAINT FK_fleet_RelItem_Release FOREIGN KEY (ReleaseId) REFERENCES fleet.Release (ReleaseId),
    CONSTRAINT CK_fleet_RelItem_Kind CHECK (Kind BETWEEN 1 AND 3)
);
GO

IF OBJECT_ID('fleet.ReleaseRing') IS NULL
CREATE TABLE fleet.ReleaseRing
(
    ReleaseId  BIGINT        NOT NULL,
    RingNo     SMALLINT      NOT NULL,
    Name       NVARCHAR(60)  NOT NULL,
    SoakHours  INT           NOT NULL,
    State      TINYINT       NOT NULL CONSTRAINT DF_fleet_Ring_State DEFAULT (1),   -- 1 Pending, 2 Active, 3 Done, 4 Failed
    StartedBy  NVARCHAR(128) NULL,
    StartedUtc DATETIME2(3)  NULL,
    DoneUtc    DATETIME2(3)  NULL,
    Note       NVARCHAR(300) NULL,
    CONSTRAINT PK_fleet_ReleaseRing PRIMARY KEY CLUSTERED (ReleaseId, RingNo),
    CONSTRAINT FK_fleet_Ring_Release FOREIGN KEY (ReleaseId) REFERENCES fleet.Release (ReleaseId),
    CONSTRAINT CK_fleet_Ring_State CHECK (State BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_Ring_Soak CHECK (SoakHours BETWEEN 0 AND 720)
);
GO

/* Append-only history for changes, freeze windows and releases. RecordUid is the id of the change, freeze window or release. */
IF OBJECT_ID('fleet.ChangeReleaseEvent') IS NULL
CREATE TABLE fleet.ChangeReleaseEvent
(
    EventId    BIGINT IDENTITY(1,1) NOT NULL,
    RecordUid  UNIQUEIDENTIFIER NOT NULL,
    AtUtc      DATETIME2(3)     NOT NULL,
    Actor      NVARCHAR(128)    NOT NULL,
    Action     NVARCHAR(30)     NOT NULL,
    Detail     NVARCHAR(300)    NULL,
    CONSTRAINT PK_fleet_ChangeReleaseEvent PRIMARY KEY CLUSTERED (EventId)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_CRE_Record' AND object_id = OBJECT_ID('fleet.ChangeReleaseEvent'))
    CREATE NONCLUSTERED INDEX IX_fleet_CRE_Record ON fleet.ChangeReleaseEvent (RecordUid, EventId);
GO

GRANT SELECT ON fleet.ChangeRequest TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.FreezeWindow TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.Release TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ReleaseItem TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ReleaseRing TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ChangeReleaseEvent TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.ChangeRequest TO atm360_api;
GRANT INSERT, UPDATE ON fleet.FreezeWindow TO atm360_api;
GRANT INSERT, UPDATE ON fleet.Release TO atm360_api;
GRANT INSERT, UPDATE ON fleet.ReleaseRing TO atm360_api;
GRANT INSERT ON fleet.ReleaseItem TO atm360_api;
GRANT INSERT ON fleet.ChangeReleaseEvent TO atm360_api;
DENY DELETE ON fleet.ChangeRequest TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.FreezeWindow TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.Release TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ReleaseItem TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ReleaseRing TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ChangeReleaseEvent TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.ReleaseItem TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.ChangeReleaseEvent TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
