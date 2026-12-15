/*==============================================================================
 ATM360 | Phase 18F | 24_Certificates.sql
 Certificate register (public facts only) and renewal tracking.
 Additive; run after 23_Firmware_Configuration.sql. Re-runnable.

 What is NOT here: private keys, key files, passwords, PFX or PEM content, or
 the certificate body. Only what an expiry or policy check needs. Revoked here
 is a record for tracking; the API's own revocation list is configured
 separately and is not changed by anything in this script.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('fleet.Certificate') IS NULL
CREATE TABLE fleet.Certificate
(
    CertId        BIGINT IDENTITY(1,1) NOT NULL,   -- also the keyset paging cursor (Seq)
    CertUid       UNIQUEIDENTIFIER NOT NULL,
    BankCode      NVARCHAR(20)     NOT NULL,
    RegionCode    NVARCHAR(50)     NOT NULL,
    VendorType    TINYINT          NULL,
    AssetUid      UNIQUEIDENTIFIER NULL,
    TerminalId    NVARCHAR(32)     NULL,
    Purpose       TINYINT          NOT NULL,       -- 1 AgentClientAuth, 2 ServerTls, 3 CommandSigning, 4 Other
    Thumbprint    VARCHAR(64)      NOT NULL,       -- upper-case hex, 40 or 64
    Subject       NVARCHAR(500)    NOT NULL,
    Issuer        NVARCHAR(500)    NOT NULL,
    SerialNumber  VARCHAR(80)      NOT NULL,
    NotBeforeUtc  DATETIME2(3)     NOT NULL,
    NotAfterUtc   DATETIME2(3)     NOT NULL,
    KeyAlgorithm  NVARCHAR(20)     NOT NULL,
    KeySizeBits   INT              NOT NULL,
    State         TINYINT          NOT NULL CONSTRAINT DF_fleet_Cert_State DEFAULT (1),   -- 1 Active, 2 Superseded, 3 Revoked
    StateReason   NVARCHAR(400)    NULL,
    FirstSeenUtc  DATETIME2(3)     NOT NULL,
    LastSeenUtc   DATETIME2(3)     NOT NULL,
    Source        NVARCHAR(100)    NOT NULL,
    Revision      BIGINT           NOT NULL CONSTRAINT DF_fleet_Cert_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_Certificate PRIMARY KEY CLUSTERED (CertId),
    CONSTRAINT UQ_fleet_Certificate_Uid UNIQUE (CertUid),
    CONSTRAINT UQ_fleet_Certificate_Thumbprint UNIQUE (Thumbprint),
    CONSTRAINT FK_fleet_Cert_Vendor FOREIGN KEY (VendorType) REFERENCES ref.VendorType (Value),
    CONSTRAINT CK_fleet_Cert_Purpose CHECK (Purpose BETWEEN 1 AND 4),
    CONSTRAINT CK_fleet_Cert_State CHECK (State BETWEEN 1 AND 3),
    CONSTRAINT CK_fleet_Cert_Thumb CHECK (Thumbprint NOT LIKE '%[^0-9A-F]%' AND LEN(Thumbprint) IN (40, 64)),
    CONSTRAINT CK_fleet_Cert_Dates CHECK (NotAfterUtc > NotBeforeUtc),
    CONSTRAINT CK_fleet_Cert_KeySize CHECK (KeySizeBits BETWEEN 128 AND 16384)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Cert_Expiry' AND object_id = OBJECT_ID('fleet.Certificate'))
    CREATE NONCLUSTERED INDEX IX_fleet_Cert_Expiry ON fleet.Certificate (State, NotAfterUtc) INCLUDE (BankCode, RegionCode, Purpose, TerminalId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_fleet_Cert_Terminal' AND object_id = OBJECT_ID('fleet.Certificate'))
    CREATE NONCLUSTERED INDEX IX_fleet_Cert_Terminal ON fleet.Certificate (TerminalId, Purpose, State) WHERE TerminalId IS NOT NULL;
GO

IF OBJECT_ID('fleet.CertificateRenewal') IS NULL
CREATE TABLE fleet.CertificateRenewal
(
    RenewalId             BIGINT IDENTITY(1,1) NOT NULL,
    RenewalUid            UNIQUEIDENTIFIER NOT NULL,
    CertId                BIGINT           NOT NULL,
    TerminalId            NVARCHAR(32)     NULL,
    Purpose               TINYINT          NOT NULL,
    State                 TINYINT          NOT NULL CONSTRAINT DF_fleet_CertRen_State DEFAULT (1),   -- 1 Open, 2 InProgress, 3 Completed, 4 Cancelled
    RequestedBy           NVARCHAR(128)    NOT NULL,
    Note                  NVARCHAR(300)    NULL,
    CreatedUtc            DATETIME2(3)     NOT NULL,
    CompletedUtc          DATETIME2(3)     NULL,
    ReplacementThumbprint VARCHAR(64)      NULL,
    Revision              BIGINT           NOT NULL CONSTRAINT DF_fleet_CertRen_Rev DEFAULT (1),
    CONSTRAINT PK_fleet_CertificateRenewal PRIMARY KEY CLUSTERED (RenewalId),
    CONSTRAINT UQ_fleet_CertificateRenewal_Uid UNIQUE (RenewalUid),
    CONSTRAINT FK_fleet_CertRen_Cert FOREIGN KEY (CertId) REFERENCES fleet.Certificate (CertId),
    CONSTRAINT CK_fleet_CertRen_State CHECK (State BETWEEN 1 AND 4)
);
/* One open renewal per certificate. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_fleet_CertRen_Open' AND object_id = OBJECT_ID('fleet.CertificateRenewal'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_fleet_CertRen_Open ON fleet.CertificateRenewal (CertId) WHERE State IN (1, 2);
GO

GRANT SELECT ON fleet.Certificate TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT ON fleet.CertificateRenewal TO atm360_api, atm360_worker, atm360_auditor;
GRANT INSERT, UPDATE ON fleet.Certificate TO atm360_api, atm360_worker;
GRANT INSERT, UPDATE ON fleet.CertificateRenewal TO atm360_api, atm360_worker;
DENY DELETE ON fleet.Certificate TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON fleet.CertificateRenewal TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
