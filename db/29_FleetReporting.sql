/*==============================================================================
 ATM360 | Phase 18O | 29_FleetReporting.sql
 Saved report schedules and report run history. Additive; run after
 28_FleetHealth_Capacity.sql. Re-runnable.

 A schedule names a report and the widest scope it may read. A run keeps its
 output only for scheduled runs. Nothing here sends a report anywhere or
 reaches a terminal. Runs are written once and never changed; rows are never
 deleted.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.ReportSchedule') IS NULL
CREATE TABLE fleet.ReportSchedule
(
    ScheduleId   BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    ScheduleUid  UNIQUEIDENTIFIER NOT NULL,
    ReportId     NVARCHAR(40)     NOT NULL,
    Name         NVARCHAR(100)    NOT NULL,
    BankCode     NVARCHAR(20)     NULL,            -- null means every bank
    RegionCode   NVARCHAR(50)     NULL,
    VendorType   TINYINT          NULL,
    Format       TINYINT          NOT NULL,       -- 1 Csv, 2 Json
    EveryHours   INT              NOT NULL,
    Enabled      BIT              NOT NULL CONSTRAINT DF_fleet_RSc_Enabled DEFAULT (1),
    NextDueUtc   DATETIME2(3)     NOT NULL,
    LastRunUtc   DATETIME2(3)     NULL,
    CreatedBy    NVARCHAR(128)    NOT NULL,
    CreatedUtc   DATETIME2(3)     NOT NULL,
    Revision     BIGINT           NOT NULL CONSTRAINT DF_fleet_RSc_Rev DEFAULT (1),
    BankKey      AS (ISNULL(BankCode, N'*')) PERSISTED,
    CONSTRAINT PK_fleet_ReportSchedule PRIMARY KEY CLUSTERED (ScheduleId),
    CONSTRAINT UQ_fleet_ReportSchedule_Uid UNIQUE (ScheduleUid),
    CONSTRAINT UQ_fleet_ReportSchedule_Name UNIQUE (BankKey, Name),
    CONSTRAINT FK_fleet_RSc_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_RSc_Format CHECK (Format BETWEEN 1 AND 2),
    CONSTRAINT CK_fleet_RSc_Every CHECK (EveryHours BETWEEN 1 AND 744)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_RSc_Due' AND object_id = OBJECT_ID('fleet.ReportSchedule'))
    CREATE NONCLUSTERED INDEX IX_fleet_RSc_Due ON fleet.ReportSchedule (NextDueUtc) WHERE Enabled = 1;
GO

IF OBJECT_ID('fleet.ReportRun') IS NULL
CREATE TABLE fleet.ReportRun
(
    RunId       BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    RunUid      UNIQUEIDENTIFIER NOT NULL,
    ScheduleUid UNIQUEIDENTIFIER NULL,
    ReportId    NVARCHAR(40)     NOT NULL,
    BankCode    NVARCHAR(20)     NULL,
    Format      TINYINT          NOT NULL,       -- 1 Csv, 2 Json
    AtUtc       DATETIME2(3)     NOT NULL,
    RequestedBy NVARCHAR(128)    NOT NULL,
    RowTotal    INT              NOT NULL,
    Chars       INT              NOT NULL,
    Truncated   BIT              NOT NULL CONSTRAINT DF_fleet_RRu_Trunc DEFAULT (0),
    Status      TINYINT          NOT NULL,       -- 1 Succeeded, 2 Failed
    Error       NVARCHAR(300)    NULL,
    Content     NVARCHAR(MAX)    NULL,
    CONSTRAINT PK_fleet_ReportRun PRIMARY KEY CLUSTERED (RunId),
    CONSTRAINT UQ_fleet_ReportRun_Uid UNIQUE (RunUid),
    CONSTRAINT FK_fleet_RRu_Schedule FOREIGN KEY (ScheduleUid) REFERENCES fleet.ReportSchedule (ScheduleUid),
    CONSTRAINT CK_fleet_RRu_Format CHECK (Format BETWEEN 1 AND 2),
    CONSTRAINT CK_fleet_RRu_Status CHECK (Status BETWEEN 1 AND 2)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_RRu_Bank' AND object_id = OBJECT_ID('fleet.ReportRun'))
    CREATE NONCLUSTERED INDEX IX_fleet_RRu_Bank ON fleet.ReportRun (BankCode, RunId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_RRu_Schedule' AND object_id = OBJECT_ID('fleet.ReportRun'))
    CREATE NONCLUSTERED INDEX IX_fleet_RRu_Schedule ON fleet.ReportRun (ScheduleUid, RunId);
GO

GRANT SELECT ON fleet.ReportSchedule TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ReportRun TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.ReportSchedule TO atm360_api;
GRANT INSERT ON fleet.ReportRun TO atm360_api;
DENY DELETE ON fleet.ReportSchedule TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ReportRun TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.ReportRun TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
