/*==============================================================================
 ATM360 | Phase 18D/18E | 23_Firmware_Configuration.sql
 Firmware catalogue (metadata, hashes, approval) and configuration baselines.
 Additive; run after 22_Inventory.sql. Re-runnable.

 What is NOT here: firmware files (the bank keeps them in its own secure store;
 StorageRef says where), keys, passwords, and any setting that touches cash,
 cards, PINs, keys or accounts. Baseline rules compare software and firmware
 versions only.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.FirmwareImage') IS NULL
CREATE TABLE fleet.FirmwareImage
(
    ImageId           INT IDENTITY(1,1) NOT NULL,
    ImageUid          UNIQUEIDENTIFIER  NOT NULL,
    VendorType        TINYINT           NOT NULL,
    ComponentClass    TINYINT           NOT NULL,
    Manufacturer      NVARCHAR(100)     NULL,
    ManufacturerKey   AS (ISNULL(Manufacturer, N'')) PERSISTED,
    ModelPattern      NVARCHAR(100)     NOT NULL,
    FirmwareVersion   NVARCHAR(64)      NOT NULL,
    Sha256            CHAR(64)          NOT NULL,
    SizeBytes         BIGINT            NOT NULL,
    StorageRef        NVARCHAR(300)     NOT NULL,
    ReleaseNotesRef   NVARCHAR(300)     NULL,
    MinCurrentVersion NVARCHAR(64)      NULL,
    Status            TINYINT           NOT NULL CONSTRAINT DF_fleet_FW_Status DEFAULT (1),   -- 1 Draft, 2 Approved, 3 Deprecated, 4 Revoked
    StatusReason      NVARCHAR(400)     NULL,
    CreatedBy         NVARCHAR(128)     NOT NULL,
    CreatedUtc        DATETIME2(3)      NOT NULL,
    ApprovedBy        NVARCHAR(128)     NULL,
    ApprovedUtc       DATETIME2(3)      NULL,
    Revision          BIGINT            NOT NULL CONSTRAINT DF_fleet_FW_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_FirmwareImage PRIMARY KEY CLUSTERED (ImageId),
    CONSTRAINT UQ_fleet_FirmwareImage_Uid UNIQUE (ImageUid),
    CONSTRAINT UQ_fleet_FirmwareImage_Release UNIQUE (VendorType, ComponentClass, ManufacturerKey, ModelPattern, FirmwareVersion),
    CONSTRAINT FK_fleet_FW_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT FK_fleet_FW_Class FOREIGN KEY (ComponentClass) REFERENCES ref.DeviceClass (Value),
    CONSTRAINT CK_fleet_FW_Status CHECK (Status BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_FW_Sha CHECK (Sha256 NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_fleet_FW_Size CHECK (SizeBytes > 0),
    CONSTRAINT CK_fleet_FW_Approver CHECK (ApprovedBy IS NULL OR ApprovedBy <> CreatedBy),   -- a release is approved by someone other than its creator
    CONSTRAINT CK_fleet_FW_Approved CHECK (Status = 1 OR ApprovedBy IS NOT NULL)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_FW_Lookup' AND object_id = OBJECT_ID('fleet.FirmwareImage'))
    CREATE NONCLUSTERED INDEX IX_fleet_FW_Lookup ON fleet.FirmwareImage (VendorType, ComponentClass, Status) INCLUDE (Manufacturer, ModelPattern, FirmwareVersion);
GO

IF OBJECT_ID('fleet.ConfigBaseline') IS NULL
CREATE TABLE fleet.ConfigBaseline
(
    BaselineId        INT IDENTITY(1,1) NOT NULL,
    BaselineUid       UNIQUEIDENTIFIER  NOT NULL,
    Name              NVARCHAR(100)     NOT NULL,
    ScopeBank         NVARCHAR(20)      NULL,
    ScopeRegion       NVARCHAR(50)      NULL,
    ScopeVendor       TINYINT           NULL,
    ScopeModelPattern NVARCHAR(100)     NULL,
    Status            TINYINT           NOT NULL CONSTRAINT DF_fleet_CB_Status DEFAULT (1),
    CreatedBy         NVARCHAR(128)     NOT NULL,
    CreatedUtc        DATETIME2(3)      NOT NULL,
    ApprovedBy        NVARCHAR(128)     NULL,
    ApprovedUtc       DATETIME2(3)      NULL,
    Revision          BIGINT            NOT NULL CONSTRAINT DF_fleet_CB_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_ConfigBaseline PRIMARY KEY CLUSTERED (BaselineId),
    CONSTRAINT UQ_fleet_ConfigBaseline_Uid UNIQUE (BaselineUid),
    CONSTRAINT UQ_fleet_ConfigBaseline_Name UNIQUE (Name),
    CONSTRAINT FK_fleet_CB_Vendor FOREIGN KEY (ScopeVendor) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_CB_Status CHECK (Status BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_CB_Approver CHECK (ApprovedBy IS NULL OR ApprovedBy <> CreatedBy)
);
GO

/* Rules are written once with the baseline and never changed (make a new baseline instead). */
IF OBJECT_ID('fleet.ConfigBaselineRule') IS NULL
CREATE TABLE fleet.ConfigBaselineRule
(
    BaselineId INT           NOT NULL,
    RuleNo     SMALLINT      NOT NULL,
    Kind       TINYINT       NOT NULL,   -- 1 SoftwareVersion, 2 FirmwareVersion
    Subject    NVARCHAR(200) NOT NULL,   -- 'Kind|Name' or 'Class|ModelPattern'
    Op         TINYINT       NOT NULL,   -- 1 Exactly, 2 AtLeast, 3 AtMost, 4 OneOf
    Expected   NVARCHAR(200) NOT NULL,
    Severity   TINYINT       NOT NULL,   -- 1 Info .. 4 Critical
    CONSTRAINT PK_fleet_ConfigBaselineRule PRIMARY KEY CLUSTERED (BaselineId, RuleNo),
    CONSTRAINT FK_fleet_CBR_Baseline FOREIGN KEY (BaselineId) REFERENCES fleet.ConfigBaseline (BaselineId),
    CONSTRAINT CK_fleet_CBR_Kind CHECK (Kind IN (1, 2)),
    CONSTRAINT CK_fleet_CBR_Op CHECK (Op BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_CBR_Severity CHECK (Severity BETWEEN 1 AND 4)
);
GO

GRANT SELECT ON fleet.FirmwareImage TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ConfigBaseline TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.ConfigBaselineRule TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.FirmwareImage TO atm360_api;
GRANT INSERT, UPDATE ON fleet.ConfigBaseline TO atm360_api;
GRANT INSERT ON fleet.ConfigBaselineRule TO atm360_api;
DENY DELETE ON fleet.FirmwareImage TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ConfigBaseline TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.ConfigBaselineRule TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.ConfigBaselineRule TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
