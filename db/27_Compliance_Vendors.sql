/*==============================================================================
 ATM360 | Phase 18J/18M | 27_Compliance_Vendors.sql
 Compliance exceptions and snapshots, vendor contact details, model support
 dates and support contracts. Additive; run after 26_Release_Change.sql.
 Re-runnable.

 Compliance results are computed from the fleet records on demand; only the
 exceptions people approve and the periodic snapshots are stored. Nothing here
 reaches a terminal. Rows are never deleted. Do not put logins or keys in the
 free-text vendor fields.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.ComplianceException') IS NULL
CREATE TABLE fleet.ComplianceException
(
    ExceptionId  BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    ExceptionUid UNIQUEIDENTIFIER NOT NULL,
    ControlId    NVARCHAR(20)     NOT NULL,
    AssetUid     UNIQUEIDENTIFIER NOT NULL,
    BankCode     NVARCHAR(20)     NOT NULL,
    RegionCode   NVARCHAR(50)     NOT NULL,
    VendorType   TINYINT          NULL,
    Reason       NVARCHAR(400)    NOT NULL,
    ExpiresUtc   DATETIME2(3)     NOT NULL,
    State        TINYINT          NOT NULL CONSTRAINT DF_fleet_CEx_State DEFAULT (1),   -- 1 Pending, 2 Approved, 3 Rejected, 4 Revoked
    RequestedBy  NVARCHAR(128)    NOT NULL,
    CreatedUtc   DATETIME2(3)     NOT NULL,
    DecidedBy    NVARCHAR(128)    NULL,
    DecidedUtc   DATETIME2(3)     NULL,
    DecisionNote NVARCHAR(300)    NULL,
    Revision     BIGINT           NOT NULL CONSTRAINT DF_fleet_CEx_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_ComplianceException PRIMARY KEY CLUSTERED (ExceptionId),
    CONSTRAINT UQ_fleet_ComplianceException_Uid UNIQUE (ExceptionUid),
    CONSTRAINT FK_fleet_CEx_Asset FOREIGN KEY (AssetUid) REFERENCES fleet.Asset (AssetUid),
    CONSTRAINT FK_fleet_CEx_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_CEx_State CHECK (State BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_CEx_Decider CHECK (DecidedBy IS NULL OR State = 4 OR DecidedBy <> RequestedBy)   -- approved or rejected by someone other than the requester
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_fleet_CEx_Active' AND object_id = OBJECT_ID('fleet.ComplianceException'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_fleet_CEx_Active ON fleet.ComplianceException (AssetUid, ControlId) WHERE State IN (1, 2);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_CEx_Scope' AND object_id = OBJECT_ID('fleet.ComplianceException'))
    CREATE NONCLUSTERED INDEX IX_fleet_CEx_Scope ON fleet.ComplianceException (BankCode, State, ExpiresUtc);
GO

IF OBJECT_ID('fleet.ComplianceSnapshot') IS NULL
CREATE TABLE fleet.ComplianceSnapshot
(
    SnapshotId    BIGINT IDENTITY(1,1) NOT NULL,
    SnapshotUid   UNIQUEIDENTIFIER NOT NULL,
    AtUtc         DATETIME2(3)     NOT NULL,
    BankCode      NVARCHAR(20)     NULL,            -- null means the whole fleet
    AssetsChecked INT              NOT NULL,
    Truncated     BIT              NOT NULL CONSTRAINT DF_fleet_CSn_Trunc DEFAULT (0),
    Score         FLOAT            NULL,            -- percent; null when nothing could be assessed
    TakenBy       NVARCHAR(128)    NOT NULL,
    CONSTRAINT PK_fleet_ComplianceSnapshot PRIMARY KEY CLUSTERED (SnapshotId),
    CONSTRAINT UQ_fleet_ComplianceSnapshot_Uid UNIQUE (SnapshotUid)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_CSn_Bank' AND object_id = OBJECT_ID('fleet.ComplianceSnapshot'))
    CREATE NONCLUSTERED INDEX IX_fleet_CSn_Bank ON fleet.ComplianceSnapshot (BankCode, SnapshotId DESC);
GO

IF OBJECT_ID('fleet.ComplianceSnapshotControl') IS NULL
CREATE TABLE fleet.ComplianceSnapshotControl
(
    SnapshotId BIGINT       NOT NULL,
    ControlId  NVARCHAR(20) NOT NULL,
    Passed     INT          NOT NULL,
    Failed     INT          NOT NULL,
    Waived     INT          NOT NULL,
    Assessed   BIT          NOT NULL,
    CONSTRAINT PK_fleet_ComplianceSnapshotControl PRIMARY KEY CLUSTERED (SnapshotId, ControlId),
    CONSTRAINT FK_fleet_CSC_Snapshot FOREIGN KEY (SnapshotId) REFERENCES fleet.ComplianceSnapshot (SnapshotId)
);
GO

IF OBJECT_ID('fleet.VendorProfile') IS NULL
CREATE TABLE fleet.VendorProfile
(
    VendorType     TINYINT        NOT NULL,
    DisplayName    NVARCHAR(100)  NOT NULL,
    SupportContact NVARCHAR(200)  NULL,
    SupportPhone   NVARCHAR(40)   NULL,
    SupportUrl     NVARCHAR(300)  NULL,
    EscalationNote NVARCHAR(500)  NULL,
    UpdatedBy      NVARCHAR(128)  NOT NULL,
    UpdatedUtc     DATETIME2(3)   NOT NULL,
    Revision       BIGINT         NOT NULL CONSTRAINT DF_fleet_VPr_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_VendorProfile PRIMARY KEY CLUSTERED (VendorType),
    CONSTRAINT FK_fleet_VPr_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_VPr_Url CHECK (SupportUrl IS NULL OR SupportUrl LIKE 'https://%')
);
GO

IF OBJECT_ID('fleet.ModelLifecycle') IS NULL
CREATE TABLE fleet.ModelLifecycle
(
    ModelId        BIGINT IDENTITY(1,1) NOT NULL,
    ModelUid       UNIQUEIDENTIFIER NOT NULL,
    VendorType     TINYINT          NOT NULL,
    ModelPattern   NVARCHAR(100)    NOT NULL,       -- * is the only wildcard
    EndOfSaleUtc   DATETIME2(3)     NULL,
    EndOfSupportUtc DATETIME2(3)    NULL,
    Notes          NVARCHAR(500)    NULL,
    UpdatedBy      NVARCHAR(128)    NOT NULL,
    UpdatedUtc     DATETIME2(3)     NOT NULL,
    Revision       BIGINT           NOT NULL CONSTRAINT DF_fleet_MLc_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_ModelLifecycle PRIMARY KEY CLUSTERED (ModelId),
    CONSTRAINT UQ_fleet_ModelLifecycle_Uid UNIQUE (ModelUid),
    CONSTRAINT UQ_fleet_ModelLifecycle_Pattern UNIQUE (VendorType, ModelPattern),
    CONSTRAINT FK_fleet_MLc_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_MLc_Dates CHECK (EndOfSaleUtc IS NOT NULL OR EndOfSupportUtc IS NOT NULL),
    CONSTRAINT CK_fleet_MLc_Order CHECK (EndOfSaleUtc IS NULL OR EndOfSupportUtc IS NULL OR EndOfSupportUtc >= EndOfSaleUtc)
);
GO

IF OBJECT_ID('fleet.SupportContract') IS NULL
CREATE TABLE fleet.SupportContract
(
    ContractId   BIGINT IDENTITY(1,1) NOT NULL,
    ContractUid  UNIQUEIDENTIFIER NOT NULL,
    VendorType   TINYINT          NOT NULL,
    BankCode     NVARCHAR(20)     NOT NULL,
    ContractRef  NVARCHAR(100)    NOT NULL,
    Description  NVARCHAR(300)    NULL,
    StartUtc     DATETIME2(3)     NOT NULL,
    EndUtc       DATETIME2(3)     NOT NULL,
    CreatedBy    NVARCHAR(128)    NOT NULL,
    CreatedUtc   DATETIME2(3)     NOT NULL,
    CancelledBy  NVARCHAR(128)    NULL,
    CancelledUtc DATETIME2(3)     NULL,
    Revision     BIGINT           NOT NULL CONSTRAINT DF_fleet_SCt_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_SupportContract PRIMARY KEY CLUSTERED (ContractId),
    CONSTRAINT UQ_fleet_SupportContract_Uid UNIQUE (ContractUid),
    CONSTRAINT UQ_fleet_SupportContract_Ref UNIQUE (VendorType, BankCode, ContractRef),
    CONSTRAINT FK_fleet_SCt_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_SCt_Window CHECK (EndUtc > StartUtc)
);
GO

GRANT SELECT ON fleet.ComplianceException TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ComplianceSnapshot TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ComplianceSnapshotControl TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.VendorProfile TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ModelLifecycle TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.SupportContract TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.ComplianceException TO atm360_api;
GRANT INSERT, UPDATE ON fleet.VendorProfile TO atm360_api;
GRANT INSERT, UPDATE ON fleet.ModelLifecycle TO atm360_api;
GRANT INSERT, UPDATE ON fleet.SupportContract TO atm360_api;
GRANT INSERT ON fleet.ComplianceSnapshot TO atm360_api, atm360_worker;
GRANT INSERT ON fleet.ComplianceSnapshotControl TO atm360_api, atm360_worker;
DENY DELETE ON fleet.ComplianceException TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ComplianceSnapshot TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ComplianceSnapshotControl TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.VendorProfile TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ModelLifecycle TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.SupportContract TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.ComplianceSnapshot TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.ComplianceSnapshotControl TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
