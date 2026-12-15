/*==============================================================================
 ATM360 | Phase 18K/18L | 28_FleetHealth_Capacity.sql
 Fleet health snapshots and refresh plans. Additive; run after
 27_Compliance_Vendors.sql. Re-runnable.

 Live status is never copied: health is computed from core.ATM, where the
 Status Projection already keeps it. Only periodic roll-ups and people's refresh
 plans are stored. Nothing here reaches a terminal. Rows are never deleted.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.HealthSnapshot') IS NULL
CREATE TABLE fleet.HealthSnapshot
(
    SnapshotId   BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    SnapshotUid  UNIQUEIDENTIFIER NOT NULL,
    AtUtc        DATETIME2(3)     NOT NULL,
    BankCode     NVARCHAR(20)     NOT NULL,
    Truncated    BIT              NOT NULL CONSTRAINT DF_fleet_HSn_Trunc DEFAULT (0),
    Assets       INT              NOT NULL,
    InService    INT              NOT NULL,
    Degraded     INT              NOT NULL,
    OutOfService INT              NOT NULL,
    Disconnected INT              NOT NULL,
    Silent       INT              NOT NULL,
    Maintenance  INT              NOT NULL,
    Unknown      INT              NOT NULL,
    NoStatus     INT              NOT NULL,
    Unlinked     INT              NOT NULL,
    Availability FLOAT            NULL,            -- percent; null when nothing could be counted
    TakenBy      NVARCHAR(128)    NOT NULL,
    CONSTRAINT PK_fleet_HealthSnapshot PRIMARY KEY CLUSTERED (SnapshotId),
    CONSTRAINT UQ_fleet_HealthSnapshot_Uid UNIQUE (SnapshotUid),
    CONSTRAINT CK_fleet_HSn_Counts CHECK (Assets >= 0 AND InService >= 0 AND Degraded >= 0 AND OutOfService >= 0 AND Disconnected >= 0 AND Silent >= 0 AND Maintenance >= 0 AND Unknown >= 0 AND NoStatus >= 0 AND Unlinked >= 0)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_HSn_Bank' AND object_id = OBJECT_ID('fleet.HealthSnapshot'))
    CREATE NONCLUSTERED INDEX IX_fleet_HSn_Bank ON fleet.HealthSnapshot (BankCode, SnapshotId DESC);
GO

IF OBJECT_ID('fleet.RefreshPlan') IS NULL
CREATE TABLE fleet.RefreshPlan
(
    PlanId     BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    PlanUid    UNIQUEIDENTIFIER NOT NULL,
    BankCode   NVARCHAR(20)     NOT NULL,
    PlanYear   SMALLINT         NOT NULL,
    PlanQuarter TINYINT         NOT NULL,       -- 1 to 4
    Units      INT              NOT NULL,
    Note       NVARCHAR(300)    NULL,
    UpdatedBy  NVARCHAR(128)    NOT NULL,
    UpdatedUtc DATETIME2(3)     NOT NULL,
    Revision   BIGINT           NOT NULL CONSTRAINT DF_fleet_RPl_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_RefreshPlan PRIMARY KEY CLUSTERED (PlanId),
    CONSTRAINT UQ_fleet_RefreshPlan_Uid UNIQUE (PlanUid),
    CONSTRAINT UQ_fleet_RefreshPlan_Period UNIQUE (BankCode, PlanYear, PlanQuarter),
    CONSTRAINT CK_fleet_RPl_Quarter CHECK (PlanQuarter BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_RPl_Units CHECK (Units BETWEEN 0 AND 100000)
);
GO

GRANT SELECT ON fleet.HealthSnapshot TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.RefreshPlan TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.RefreshPlan TO atm360_api;
GRANT INSERT ON fleet.HealthSnapshot TO atm360_api, atm360_worker;
DENY DELETE ON fleet.HealthSnapshot TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.RefreshPlan TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.HealthSnapshot TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
