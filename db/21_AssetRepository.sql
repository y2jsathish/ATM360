/*==============================================================================
 ATM360 | Phase 18A | 21_AssetRepository.sql
 Fleet asset repository: banks, regions, sites, assets, and the append-only
 lifecycle and change history. Additive; run after 20_VynamicView.sql.
 Re-runnable: every object is created only if missing.

 Nothing here switches a feature on (the application's FleetManagement:Enabled
 setting is false by default) and nothing here touches an existing table.

 What is NOT in this script, on purpose:
   - Any cash, card, PIN, EPP, account, customer or transaction column. An asset
     is a machine record, not a financial one.
   - Any key, password or certificate private material.
   - Delete. Assets are retired by state; no role may DELETE a fleet row.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
IF SCHEMA_ID('fleet') IS NULL EXEC ('CREATE SCHEMA fleet AUTHORIZATION dbo');   -- fleet management
GO

/*----------------------------------------------------------------- lookups */
IF OBJECT_ID('fleet.AssetState') IS NULL
CREATE TABLE fleet.AssetState (Value TINYINT NOT NULL CONSTRAINT PK_fleet_AssetState PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_fleet_AssetState_Name UNIQUE);
IF OBJECT_ID('fleet.OwnershipType') IS NULL
CREATE TABLE fleet.OwnershipType (Value TINYINT NOT NULL CONSTRAINT PK_fleet_OwnershipType PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_fleet_OwnershipType_Name UNIQUE);
GO
MERGE fleet.AssetState AS t USING (VALUES
 (1,'Ordered'),(2,'Received'),(3,'InStock'),(4,'Provisioning'),(5,'Active'),(6,'Maintenance'),
 (7,'Decommissioning'),(8,'Decommissioned'),(9,'Disposed'),(10,'Lost'),(11,'Cancelled')) AS s (Value, Name)
ON t.Value = s.Value WHEN NOT MATCHED THEN INSERT (Value, Name) VALUES (s.Value, s.Name);
MERGE fleet.OwnershipType AS t USING (VALUES (1,'Owned'),(2,'Leased'),(3,'ManagedService'),(4,'ThirdParty')) AS s (Value, Name)
ON t.Value = s.Value WHEN NOT MATCHED THEN INSERT (Value, Name) VALUES (s.Value, s.Name);
GO

/*------------------------------------------------------------------- Bank */
IF OBJECT_ID('fleet.Bank') IS NULL
CREATE TABLE fleet.Bank
(
    BankId      INT IDENTITY(1,1) NOT NULL,
    BankUid     UNIQUEIDENTIFIER  NOT NULL CONSTRAINT DF_fleet_Bank_Uid DEFAULT (NEWSEQUENTIALID()),
    BankCode    NVARCHAR(20)      NOT NULL,
    Name        NVARCHAR(150)     NOT NULL,
    IsActive    BIT               NOT NULL CONSTRAINT DF_fleet_Bank_Active DEFAULT (1),
    CreatedUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Bank_Created DEFAULT (SYSUTCDATETIME()),
    ModifiedUtc DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Bank_Modified DEFAULT (SYSUTCDATETIME()),
    RowVer      ROWVERSION        NOT NULL,
    CONSTRAINT PK_fleet_Bank PRIMARY KEY CLUSTERED (BankId),
    CONSTRAINT UQ_fleet_Bank_Uid UNIQUE (BankUid),
    CONSTRAINT UQ_fleet_Bank_Code UNIQUE (BankCode)
);
GO

/*----------------------------------------------------------------- Region */
IF OBJECT_ID('fleet.Region') IS NULL
CREATE TABLE fleet.Region
(
    RegionId    INT IDENTITY(1,1) NOT NULL,
    BankId      INT               NOT NULL,
    RegionCode  NVARCHAR(50)      NOT NULL,   -- matches core.ATM.Region text
    Name        NVARCHAR(150)     NOT NULL,
    IsActive    BIT               NOT NULL CONSTRAINT DF_fleet_Region_Active DEFAULT (1),
    CreatedUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Region_Created DEFAULT (SYSUTCDATETIME()),
    RowVer      ROWVERSION        NOT NULL,
    CONSTRAINT PK_fleet_Region PRIMARY KEY CLUSTERED (RegionId),
    CONSTRAINT FK_fleet_Region_Bank FOREIGN KEY (BankId) REFERENCES fleet.Bank (BankId),
    CONSTRAINT UQ_fleet_Region_Code UNIQUE (BankId, RegionCode)
);
GO

/*------------------------------------------------------------------- Site */
IF OBJECT_ID('fleet.Site') IS NULL
CREATE TABLE fleet.Site
(
    SiteId          INT IDENTITY(1,1) NOT NULL,
    SiteUid         UNIQUEIDENTIFIER  NOT NULL CONSTRAINT DF_fleet_Site_Uid DEFAULT (NEWSEQUENTIALID()),
    BankId          INT               NOT NULL,
    RegionId        INT               NOT NULL,
    SiteCode        NVARCHAR(50)      NOT NULL,
    Name            NVARCHAR(150)     NOT NULL,
    SiteType        TINYINT           NOT NULL CONSTRAINT DF_fleet_Site_Type DEFAULT (1),   -- 1 Branch, 2 OffSite, 3 Kiosk, 4 Lobby, 5 Other
    AddressLine     NVARCHAR(200)     NULL,
    City            NVARCHAR(100)     NULL,
    Country         CHAR(2)           NULL,
    Latitude        DECIMAL(9,6)      NULL,
    Longitude       DECIMAL(9,6)      NULL,
    SiteCriticality TINYINT           NOT NULL CONSTRAINT DF_fleet_Site_Crit DEFAULT (0),
    IsActive        BIT               NOT NULL CONSTRAINT DF_fleet_Site_Active DEFAULT (1),
    CreatedUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Site_Created DEFAULT (SYSUTCDATETIME()),
    ModifiedUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Site_Modified DEFAULT (SYSUTCDATETIME()),
    RowVer          ROWVERSION        NOT NULL,
    CONSTRAINT PK_fleet_Site PRIMARY KEY CLUSTERED (SiteId),
    CONSTRAINT UQ_fleet_Site_Uid UNIQUE (SiteUid),
    CONSTRAINT UQ_fleet_Site_Code UNIQUE (BankId, SiteCode),
    CONSTRAINT FK_fleet_Site_Bank FOREIGN KEY (BankId) REFERENCES fleet.Bank (BankId),
    CONSTRAINT FK_fleet_Site_Region FOREIGN KEY (RegionId) REFERENCES fleet.Region (RegionId),
    CONSTRAINT FK_fleet_Site_Criticality FOREIGN KEY (SiteCriticality) REFERENCES ref.SiteCriticality (Value),
    CONSTRAINT CK_fleet_Site_Latitude CHECK (Latitude IS NULL OR Latitude BETWEEN -90 AND 90),
    CONSTRAINT CK_fleet_Site_Longitude CHECK (Longitude IS NULL OR Longitude BETWEEN -180 AND 180)
);
GO

/*------------------------------------------------------------------ Asset */
IF OBJECT_ID('fleet.Asset') IS NULL
CREATE TABLE fleet.Asset
(
    AssetId         INT IDENTITY(1,1) NOT NULL,
    AssetUid        UNIQUEIDENTIFIER  NOT NULL CONSTRAINT DF_fleet_Asset_Uid DEFAULT (NEWSEQUENTIALID()),
    BankId          INT               NOT NULL,
    RegionId        INT               NOT NULL,
    SiteId          INT               NULL,
    AssetTag        NVARCHAR(32)      NOT NULL,
    VendorType      TINYINT           NOT NULL,
    Model           NVARCHAR(100)     NOT NULL,
    SerialNumber    NVARCHAR(64)      NOT NULL,
    TerminalId      NVARCHAR(32)      NULL,   -- the monitored terminal id once provisioned; matches core.ATM.TerminalId
    AtmId           INT               NULL,   -- link to the live monitored terminal; NULL until the agent reports it
    State           TINYINT           NOT NULL CONSTRAINT DF_fleet_Asset_State DEFAULT (1),
    Ownership       TINYINT           NOT NULL CONSTRAINT DF_fleet_Asset_Own DEFAULT (1),
    PurchaseOrder   NVARCHAR(64)      NULL,
    PurchasedUtc    DATETIME2(3)      NULL,
    ReceivedUtc     DATETIME2(3)      NULL,
    CommissionedUtc DATETIME2(3)      NULL,
    WarrantyEndUtc  DATETIME2(3)      NULL,
    LeaseEndUtc     DATETIME2(3)      NULL,
    ServiceProvider NVARCHAR(100)     NULL,
    Notes           NVARCHAR(500)     NULL,
    CreatedUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Asset_Created DEFAULT (SYSUTCDATETIME()),
    CreatedBy       NVARCHAR(128)     NOT NULL,
    ModifiedUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_fleet_Asset_Modified DEFAULT (SYSUTCDATETIME()),
    Revision        BIGINT            NOT NULL CONSTRAINT DF_fleet_Asset_Rev DEFAULT (1),   -- optimistic concurrency; the application and the procedure both add 1 per write
    RowVer          ROWVERSION        NOT NULL,
    CONSTRAINT PK_fleet_Asset PRIMARY KEY CLUSTERED (AssetId),
    CONSTRAINT UQ_fleet_Asset_Uid UNIQUE (AssetUid),
    CONSTRAINT UQ_fleet_Asset_Tag UNIQUE (BankId, AssetTag),
    CONSTRAINT FK_fleet_Asset_Bank FOREIGN KEY (BankId) REFERENCES fleet.Bank (BankId),
    CONSTRAINT FK_fleet_Asset_Region FOREIGN KEY (RegionId) REFERENCES fleet.Region (RegionId),
    CONSTRAINT FK_fleet_Asset_Site FOREIGN KEY (SiteId) REFERENCES fleet.Site (SiteId),
    CONSTRAINT FK_fleet_Asset_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT FK_fleet_Asset_Atm FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT FK_fleet_Asset_State FOREIGN KEY (State) REFERENCES fleet.AssetState (Value),
    CONSTRAINT FK_fleet_Asset_Ownership FOREIGN KEY (Ownership) REFERENCES fleet.OwnershipType (Value),
    CONSTRAINT CK_fleet_Asset_Serial CHECK (LEN(LTRIM(RTRIM(SerialNumber))) > 0)
);
GO

-- A serial number is unique per vendor among assets still in the books (a disposed or cancelled record may be re-registered if a machine returns).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_fleet_Asset_VendorSerial' AND object_id = OBJECT_ID('fleet.Asset'))
    CREATE UNIQUE NONCLUSTERED INDEX UQ_fleet_Asset_VendorSerial ON fleet.Asset (VendorType, SerialNumber) WHERE State <> 9 AND State <> 11;
-- One asset per monitored terminal.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_fleet_Asset_Atm' AND object_id = OBJECT_ID('fleet.Asset'))
    CREATE UNIQUE NONCLUSTERED INDEX UQ_fleet_Asset_Atm ON fleet.Asset (AtmId) WHERE AtmId IS NOT NULL AND State <> 9 AND State <> 11;
-- Scoped lists: bank, then region, then vendor, then state; keyset paged on AssetId.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Asset_Scope' AND object_id = OBJECT_ID('fleet.Asset'))
    CREATE NONCLUSTERED INDEX IX_fleet_Asset_Scope ON fleet.Asset (BankId, RegionId, VendorType, State) INCLUDE (AssetTag, Model, SerialNumber, TerminalId, SiteId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_fleet_Asset_Terminal' AND object_id = OBJECT_ID('fleet.Asset'))
    CREATE UNIQUE NONCLUSTERED INDEX UQ_fleet_Asset_Terminal ON fleet.Asset (TerminalId) WHERE TerminalId IS NOT NULL AND State <> 9 AND State <> 11;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Asset_Warranty' AND object_id = OBJECT_ID('fleet.Asset'))
    CREATE NONCLUSTERED INDEX IX_fleet_Asset_Warranty ON fleet.Asset (WarrantyEndUtc) INCLUDE (BankId, RegionId, VendorType) WHERE WarrantyEndUtc IS NOT NULL AND State <> 8 AND State <> 9 AND State <> 11;
GO

/*------------------------------------------------------- AssetStateHistory */
IF OBJECT_ID('fleet.AssetStateHistory') IS NULL
CREATE TABLE fleet.AssetStateHistory
(
    HistoryId    BIGINT IDENTITY(1,1) NOT NULL,
    AssetId      INT              NOT NULL,
    FromState    TINYINT          NULL,       -- NULL for the first row
    ToState      TINYINT          NOT NULL,
    ChangedUtc   DATETIME2(3)     NOT NULL CONSTRAINT DF_fleet_ASH_Changed DEFAULT (SYSUTCDATETIME()),
    RequestedBy  NVARCHAR(128)    NOT NULL,
    ApprovedBy   NVARCHAR(128)    NULL,
    Reason       NVARCHAR(300)    NULL,
    ChangeRef    NVARCHAR(100)    NULL,       -- change request (18N) or workflow (18G/18H) reference
    CONSTRAINT PK_fleet_AssetStateHistory PRIMARY KEY CLUSTERED (HistoryId),
    CONSTRAINT FK_fleet_ASH_Asset FOREIGN KEY (AssetId) REFERENCES fleet.Asset (AssetId),
    CONSTRAINT FK_fleet_ASH_To FOREIGN KEY (ToState) REFERENCES fleet.AssetState (Value),
    CONSTRAINT CK_fleet_ASH_Distinct CHECK (ApprovedBy IS NULL OR ApprovedBy <> RequestedBy)   -- segregation of duties, also enforced in the service
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_ASH_Asset' AND object_id = OBJECT_ID('fleet.AssetStateHistory'))
    CREATE NONCLUSTERED INDEX IX_fleet_ASH_Asset ON fleet.AssetStateHistory (AssetId, HistoryId);
GO

/*------------------------------------------------------------ AssetChange */
IF OBJECT_ID('fleet.AssetChange') IS NULL
CREATE TABLE fleet.AssetChange
(
    ChangeId    BIGINT IDENTITY(1,1) NOT NULL,
    AssetId     INT              NOT NULL,
    ChangedUtc  DATETIME2(3)     NOT NULL CONSTRAINT DF_fleet_AC_Changed DEFAULT (SYSUTCDATETIME()),
    ChangedBy   NVARCHAR(128)    NOT NULL,
    FieldName   NVARCHAR(50)     NOT NULL,
    OldValue    NVARCHAR(500)    NULL,
    NewValue    NVARCHAR(500)    NULL,
    CONSTRAINT PK_fleet_AssetChange PRIMARY KEY CLUSTERED (ChangeId),
    CONSTRAINT FK_fleet_AC_Asset FOREIGN KEY (AssetId) REFERENCES fleet.Asset (AssetId)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_AC_Asset' AND object_id = OBJECT_ID('fleet.AssetChange'))
    CREATE NONCLUSTERED INDEX IX_fleet_AC_Asset ON fleet.AssetChange (AssetId, ChangeId);
GO

/*------------------------------------------------ usp_ChangeAssetState
  One transaction: check the move against the allowed table, write the new state and the history row. The application also
  checks the table (AssetLifecycle), so a bad request is refused before it gets here; this is the backstop for any other caller.
  The version check makes two people moving the same asset at once safe: the second one gets @Result = 'Conflict'. */
CREATE OR ALTER PROCEDURE fleet.usp_ChangeAssetState
    @AssetId INT, @ToState TINYINT, @ExpectedRevision BIGINT,
    @RequestedBy NVARCHAR(128), @ApprovedBy NVARCHAR(128) = NULL, @Reason NVARCHAR(300) = NULL, @ChangeRef NVARCHAR(100) = NULL,
    @Result VARCHAR(20) OUTPUT
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    DECLARE @from TINYINT;
    BEGIN TRAN;
    SELECT @from = State FROM fleet.Asset WITH (UPDLOCK, HOLDLOCK) WHERE AssetId = @AssetId AND Revision = @ExpectedRevision;
    IF @from IS NULL
    BEGIN
        SET @Result = CASE WHEN EXISTS (SELECT 1 FROM fleet.Asset WHERE AssetId = @AssetId) THEN 'Conflict' ELSE 'NotFound' END;
        ROLLBACK; RETURN;
    END
    IF NOT EXISTS (SELECT 1 FROM (VALUES
        (1,2),(1,11),(2,3),(3,4),(4,5),(4,3),(5,6),(6,5),(5,7),(6,7),(3,7),(7,8),(8,9),(5,10),(3,10),(10,5),(10,8)) a (F, T)
        WHERE a.F = @from AND a.T = @ToState)
    BEGIN
        SET @Result = 'NotAllowed'; ROLLBACK; RETURN;
    END
    IF @ToState = 5 AND NOT EXISTS (SELECT 1 FROM fleet.Asset WHERE AssetId = @AssetId AND TerminalId IS NOT NULL)
    BEGIN
        SET @Result = 'NotAllowed'; ROLLBACK; RETURN;
    END
    IF @ToState IN (7,8,9,10) AND (@ApprovedBy IS NULL OR @ApprovedBy = @RequestedBy)
    BEGIN
        SET @Result = 'NeedsApproval'; ROLLBACK; RETURN;
    END
    UPDATE fleet.Asset SET State = @ToState, ModifiedUtc = SYSUTCDATETIME(), Revision = Revision + 1,
           CommissionedUtc = CASE WHEN @ToState = 5 AND CommissionedUtc IS NULL THEN SYSUTCDATETIME() ELSE CommissionedUtc END,
           ReceivedUtc     = CASE WHEN @ToState = 2 AND ReceivedUtc IS NULL THEN SYSUTCDATETIME() ELSE ReceivedUtc END
     WHERE AssetId = @AssetId;
    INSERT fleet.AssetStateHistory (AssetId, FromState, ToState, RequestedBy, ApprovedBy, Reason, ChangeRef)
    VALUES (@AssetId, @from, @ToState, @RequestedBy, @ApprovedBy, @Reason, @ChangeRef);
    COMMIT;
    SET @Result = 'Ok';
END;
GO

/*------------------------------------------------------ views for reporting */
CREATE OR ALTER VIEW fleet.vw_AssetCurrent AS
SELECT a.AssetId, a.AssetUid, b.BankCode, r.RegionCode, s.SiteCode, a.AssetTag, v.Name AS Vendor, a.Model, a.SerialNumber,
       a.TerminalId, a.AtmId, st.Name AS State, o.Name AS Ownership, a.CommissionedUtc, a.WarrantyEndUtc, a.LeaseEndUtc
FROM fleet.Asset a
JOIN fleet.Bank b ON b.BankId = a.BankId
JOIN fleet.Region r ON r.RegionId = a.RegionId
LEFT JOIN fleet.Site s ON s.SiteId = a.SiteId
JOIN ref.VendorType v ON v.Value = a.VendorType
JOIN fleet.AssetState st ON st.Value = a.State
JOIN fleet.OwnershipType o ON o.Value = a.Ownership;
GO

/* Permissions. Least privilege. History is append only; nothing in fleet can be deleted. */
GRANT SELECT ON SCHEMA::fleet TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT, INSERT, UPDATE ON fleet.Bank TO atm360_api;
GRANT SELECT, INSERT, UPDATE ON fleet.Region TO atm360_api;
GRANT SELECT, INSERT, UPDATE ON fleet.Site TO atm360_api;
GRANT SELECT, INSERT, UPDATE ON fleet.Asset TO atm360_api;
GRANT SELECT, UPDATE ON fleet.Asset TO atm360_worker;                       -- reconciliation job links assets to monitored terminals
GRANT INSERT ON fleet.AssetChange TO atm360_api, atm360_worker;
GRANT INSERT ON fleet.AssetStateHistory TO atm360_api;
GRANT EXECUTE ON fleet.usp_ChangeAssetState TO atm360_api;
DENY DELETE ON SCHEMA::fleet TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE, DELETE ON fleet.AssetStateHistory TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY UPDATE, DELETE ON fleet.AssetChange TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
