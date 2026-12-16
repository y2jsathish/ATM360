/*==============================================================================
 ATM360 | Phase 18B/18C | 22_Inventory.sql
 Hardware and software inventory per asset, and its append-only change log.
 Additive; run after 21_AssetRepository.sql. Re-runnable.

 Source of the data: the platform already collects device identity from the
 agent (core.ATMDevice: class, manufacturer, model, serial, firmware) and host
 versions (core.HostTelemetry: BIOS, OS, XFS manager, management engine). The
 inventory job reads those for assets linked to a monitored terminal and keeps
 a history here. No new agent protocol and no command to any terminal.

 What is NOT here: counts, levels or contents of any cash or media unit, key
 or card material, or any customer data. A component is a part (class, make,
 model, serial, firmware), not its contents.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.HardwareComponent') IS NULL
CREATE TABLE fleet.HardwareComponent
(
    AssetId        INT           NOT NULL,
    ComponentClass TINYINT       NOT NULL,           -- values of ref.DeviceClass
    LogicalName    NVARCHAR(64)  NOT NULL,
    Manufacturer   NVARCHAR(100) NULL,
    Model          NVARCHAR(100) NULL,
    SerialNumber   NVARCHAR(100) NULL,
    FirmwareVersion NVARCHAR(64) NULL,
    FirstSeenUtc   DATETIME2(3)  NOT NULL,
    LastSeenUtc    DATETIME2(3)  NOT NULL,
    RemovedUtc     DATETIME2(3)  NULL,               -- set when the component stops being reported; kept for history
    CONSTRAINT PK_fleet_HardwareComponent PRIMARY KEY CLUSTERED (AssetId, ComponentClass, LogicalName),
    CONSTRAINT FK_fleet_HW_Asset FOREIGN KEY (AssetId) REFERENCES fleet.Asset (AssetId),
    CONSTRAINT FK_fleet_HW_Class FOREIGN KEY (ComponentClass) REFERENCES ref.DeviceClass (Value)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_HW_Firmware' AND object_id = OBJECT_ID('fleet.HardwareComponent'))
    CREATE NONCLUSTERED INDEX IX_fleet_HW_Firmware ON fleet.HardwareComponent (ComponentClass, Manufacturer, Model, FirmwareVersion) INCLUDE (AssetId) WHERE RemovedUtc IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_HW_Serial' AND object_id = OBJECT_ID('fleet.HardwareComponent'))
    CREATE NONCLUSTERED INDEX IX_fleet_HW_Serial ON fleet.HardwareComponent (SerialNumber) INCLUDE (AssetId) WHERE SerialNumber IS NOT NULL;
GO

IF OBJECT_ID('fleet.SoftwareItem') IS NULL
CREATE TABLE fleet.SoftwareItem
(
    AssetId      INT           NOT NULL,
    Kind         TINYINT       NOT NULL,   -- 1 OperatingSystem, 2 Bios, 3 XfsManager, 4 ManagementEngine, 5 Agent, 6 Other
    Name         NVARCHAR(100) NOT NULL,
    Version      NVARCHAR(100) NULL,
    FirstSeenUtc DATETIME2(3)  NOT NULL,
    LastSeenUtc  DATETIME2(3)  NOT NULL,
    RemovedUtc   DATETIME2(3)  NULL,
    CONSTRAINT PK_fleet_SoftwareItem PRIMARY KEY CLUSTERED (AssetId, Kind, Name),
    CONSTRAINT FK_fleet_SW_Asset FOREIGN KEY (AssetId) REFERENCES fleet.Asset (AssetId),
    CONSTRAINT CK_fleet_SW_Kind CHECK (Kind BETWEEN 1 AND 6)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_SW_Version' AND object_id = OBJECT_ID('fleet.SoftwareItem'))
    CREATE NONCLUSTERED INDEX IX_fleet_SW_Version ON fleet.SoftwareItem (Kind, Name, Version) INCLUDE (AssetId) WHERE RemovedUtc IS NULL;
GO

/* Append only. One row per detected change. */
IF OBJECT_ID('fleet.InventoryChange') IS NULL
CREATE TABLE fleet.InventoryChange
(
    ChangeId  BIGINT IDENTITY(1,1) NOT NULL,
    AssetId   INT           NOT NULL,
    AtUtc     DATETIME2(3)  NOT NULL,
    ChangeType TINYINT      NOT NULL,   -- see InventoryChangeType in ATM360.Inventory
    Subject   NVARCHAR(200) NOT NULL,
    OldValue  NVARCHAR(200) NULL,
    NewValue  NVARCHAR(200) NULL,
    CONSTRAINT PK_fleet_InventoryChange PRIMARY KEY CLUSTERED (ChangeId),
    CONSTRAINT FK_fleet_IC_Asset FOREIGN KEY (AssetId) REFERENCES fleet.Asset (AssetId)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_IC_Asset' AND object_id = OBJECT_ID('fleet.InventoryChange'))
    CREATE NONCLUSTERED INDEX IX_fleet_IC_Asset ON fleet.InventoryChange (AssetId, ChangeId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_IC_Time' AND object_id = OBJECT_ID('fleet.InventoryChange'))
    CREATE NONCLUSTERED INDEX IX_fleet_IC_Time ON fleet.InventoryChange (AtUtc) INCLUDE (AssetId, ChangeType);
GO

/* What the job reads: one row per component for every linked, live asset. */
CREATE OR ALTER VIEW fleet.vw_ReportedComponents AS
SELECT a.AssetId, d.DeviceClass AS ComponentClass, d.LogicalName, d.Manufacturer, d.Model, d.SerialNumber, d.FirmwareVersion
FROM fleet.Asset a
JOIN core.ATMDevice d ON d.AtmId = a.AtmId AND d.IsActive = 1
WHERE a.AtmId IS NOT NULL AND a.State NOT IN (9, 11);
GO

/* What the job reads: host versions for every linked, live asset. */
CREATE OR ALTER VIEW fleet.vw_ReportedHostVersions AS
SELECT a.AssetId, h.CapturedUtc, h.OsName, h.BiosVendor, h.BiosVersion, h.XfsManagerVersion, h.AmtVersion, a2.AgentVersion
FROM fleet.Asset a
JOIN core.HostTelemetry h ON h.AtmId = a.AtmId
JOIN core.ATM a2 ON a2.AtmId = a.AtmId
WHERE a.State NOT IN (9, 11);
GO

CREATE OR ALTER VIEW fleet.vw_SoftwareVersionSummary AS
SELECT a.BankId, a.RegionId, a.VendorType, s.Kind, s.Name, s.Version, COUNT_BIG(*) AS Assets
FROM fleet.SoftwareItem s JOIN fleet.Asset a ON a.AssetId = s.AssetId
WHERE s.RemovedUtc IS NULL
GROUP BY a.BankId, a.RegionId, a.VendorType, s.Kind, s.Name, s.Version;
GO

CREATE OR ALTER VIEW fleet.vw_FirmwareSummary AS
SELECT a.BankId, a.RegionId, a.VendorType, h.ComponentClass, h.Manufacturer, h.Model, h.FirmwareVersion, COUNT_BIG(*) AS Components
FROM fleet.HardwareComponent h JOIN fleet.Asset a ON a.AssetId = h.AssetId
WHERE h.RemovedUtc IS NULL
GROUP BY a.BankId, a.RegionId, a.VendorType, h.ComponentClass, h.Manufacturer, h.Model, h.FirmwareVersion;
GO

/* Permissions. The sync job (worker) writes; the API reads. History is append only; nothing is deleted. */
GRANT SELECT ON fleet.HardwareComponent TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.SoftwareItem TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.InventoryChange TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.vw_ReportedComponents TO atm360_worker;
GRANT SELECT ON fleet.vw_ReportedHostVersions TO atm360_worker;
GRANT INSERT, UPDATE ON fleet.HardwareComponent TO atm360_worker;
GRANT INSERT, UPDATE ON fleet.SoftwareItem TO atm360_worker;
GRANT INSERT ON fleet.InventoryChange TO atm360_worker;
DENY DELETE ON fleet.HardwareComponent TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.SoftwareItem TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.InventoryChange TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE ON fleet.InventoryChange TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
