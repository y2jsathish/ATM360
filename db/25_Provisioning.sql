/*==============================================================================
 ATM360 | Phase 18G/18H | 25_Provisioning.sql
 Provisioning and decommissioning cases: the checklist, the approvals and an
 append-only history. Additive; run after 24_Certificates.sql. Re-runnable.

 A case records people's confirmations and who approved what. The asset's own
 state changes still go through the asset repository (21_AssetRepository.sql),
 including its dual-control rule. Nothing here reaches a terminal.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.WorkflowCase') IS NULL
CREATE TABLE fleet.WorkflowCase
(
    CaseId        BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    CaseUid       UNIQUEIDENTIFIER NOT NULL,
    Kind          TINYINT          NOT NULL,       -- 1 Provisioning, 2 Decommissioning
    AssetUid      UNIQUEIDENTIFIER NOT NULL,
    BankCode      NVARCHAR(20)     NOT NULL,
    RegionCode    NVARCHAR(50)     NOT NULL,
    VendorType    TINYINT          NULL,
    TerminalId    NVARCHAR(32)     NULL,
    State         TINYINT          NOT NULL CONSTRAINT DF_fleet_Case_State DEFAULT (1),   -- 1 Open, 2 Approved, 3 Completed, 4 Cancelled
    Reason        NVARCHAR(300)    NOT NULL,
    OpenedBy      NVARCHAR(128)    NOT NULL,
    OpenedUtc     DATETIME2(3)     NOT NULL,
    ApprovedBy    NVARCHAR(128)    NULL,
    ApprovedUtc   DATETIME2(3)     NULL,
    CompletedBy   NVARCHAR(128)    NULL,
    CompletedUtc  DATETIME2(3)     NULL,
    DisposedBy    NVARCHAR(128)    NULL,
    DisposedUtc   DATETIME2(3)     NULL,
    CancelReason  NVARCHAR(300)    NULL,
    Revision      BIGINT           NOT NULL CONSTRAINT DF_fleet_Case_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_WorkflowCase PRIMARY KEY CLUSTERED (CaseId),
    CONSTRAINT UQ_fleet_WorkflowCase_Uid UNIQUE (CaseUid),
    CONSTRAINT FK_fleet_Case_Asset FOREIGN KEY (AssetUid) REFERENCES fleet.Asset (AssetUid),
    CONSTRAINT FK_fleet_Case_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_Case_Kind CHECK (Kind IN (1, 2)),
    CONSTRAINT CK_fleet_Case_State CHECK (State BETWEEN 1 AND 4),
    -- the same second-person rules the service applies
    CONSTRAINT CK_fleet_Case_Approver CHECK (ApprovedBy IS NULL OR ApprovedBy <> OpenedBy),
    CONSTRAINT CK_fleet_Case_Completer CHECK (CompletedBy IS NULL OR CompletedBy <> OpenedBy),
    CONSTRAINT CK_fleet_Case_Disposer CHECK (DisposedBy IS NULL OR DisposedBy <> OpenedBy)
);
/* One active (Open or Approved) case per asset. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_fleet_Case_Active' AND object_id = OBJECT_ID('fleet.WorkflowCase'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_fleet_Case_Active ON fleet.WorkflowCase (AssetUid) WHERE State IN (1, 2);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Case_Scope' AND object_id = OBJECT_ID('fleet.WorkflowCase'))
    CREATE NONCLUSTERED INDEX IX_fleet_Case_Scope ON fleet.WorkflowCase (BankCode, RegionCode, Kind, State);
GO

IF OBJECT_ID('fleet.WorkflowStep') IS NULL
CREATE TABLE fleet.WorkflowStep
(
    CaseId    BIGINT        NOT NULL,
    StepNo    SMALLINT      NOT NULL,
    StepKey   NVARCHAR(50)  NOT NULL,
    Title     NVARCHAR(200) NOT NULL,
    DoneBy    NVARCHAR(128) NULL,
    DoneUtc   DATETIME2(3)  NULL,
    Note      NVARCHAR(300) NULL,
    CONSTRAINT PK_fleet_WorkflowStep PRIMARY KEY CLUSTERED (CaseId, StepNo),
    CONSTRAINT UQ_fleet_WorkflowStep_Key UNIQUE (CaseId, StepKey),
    CONSTRAINT FK_fleet_Step_Case FOREIGN KEY (CaseId) REFERENCES fleet.WorkflowCase (CaseId)
);
GO

/* Append-only history. */
IF OBJECT_ID('fleet.WorkflowEvent') IS NULL
CREATE TABLE fleet.WorkflowEvent
(
    EventId  BIGINT IDENTITY(1,1) NOT NULL,
    CaseId   BIGINT        NOT NULL,
    AtUtc    DATETIME2(3)  NOT NULL,
    Actor    NVARCHAR(128) NOT NULL,
    Action   NVARCHAR(30)  NOT NULL,
    Detail   NVARCHAR(300) NULL,
    CONSTRAINT PK_fleet_WorkflowEvent PRIMARY KEY CLUSTERED (EventId),
    CONSTRAINT FK_fleet_Event_Case FOREIGN KEY (CaseId) REFERENCES fleet.WorkflowCase (CaseId)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Event_Case' AND object_id = OBJECT_ID('fleet.WorkflowEvent'))
    CREATE NONCLUSTERED INDEX IX_fleet_Event_Case ON fleet.WorkflowEvent (CaseId, EventId);
GO

GRANT SELECT ON fleet.WorkflowCase TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.WorkflowStep TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.WorkflowEvent TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.WorkflowCase TO atm360_api;
GRANT INSERT, UPDATE ON fleet.WorkflowStep TO atm360_api;
GRANT INSERT ON fleet.WorkflowEvent TO atm360_api;
DENY DELETE ON fleet.WorkflowCase TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.WorkflowStep TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.WorkflowEvent TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.WorkflowEvent TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
