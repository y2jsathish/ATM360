/*==============================================================================
 ATM360 | Phase 20 | 32_RemoteOps_EJ.sql
 Remote operations extension (file transfer, execution steps, reboot evidence) and the
 Electronic Journal (EJ) metadata store. Additive; run after 31_CashAcceptorUnits.sql.
 Re-runnable: every object is created only if missing. Rollback: Rollback_32_RemoteOps_EJ.sql.

 Approved design: docs/architecture/phase20/PHASE-20-02-SCHEMA-PROPOSAL.md.
 Nothing here switches a feature on (RemoteOperations:EnabledCommandTypes stays empty, Ej:Enabled false).

 NOT in this script, on purpose:
   - EJ content. Files live in the encrypted repository; SQL keeps metadata and a storage reference only.
   - Raw EJ paths in any ops table. Paths exist only in ej.PolicyRoot; everything else uses RootId.
   - Keys. KeyId names a key held outside the database.
 STATUS: written without access to a SQL Server. Not yet applied or run anywhere.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
IF SCHEMA_ID('ej') IS NULL EXEC ('CREATE SCHEMA ej AUTHORIZATION dbo');   -- electronic journal metadata
GO

/* ---- Additions to ops.Command (all nullable: existing rows and code are unaffected) ---- */
IF COL_LENGTH('ops.Command', 'RiskClass') IS NULL ALTER TABLE ops.Command ADD RiskClass TINYINT NULL;                       -- 1 Low 2 Medium 3 High 4 Critical, derived by the application
IF COL_LENGTH('ops.Command', 'MaintenanceWindowStartUtc') IS NULL ALTER TABLE ops.Command ADD MaintenanceWindowStartUtc DATETIME2(3) NULL;
IF COL_LENGTH('ops.Command', 'MaintenanceWindowEndUtc') IS NULL ALTER TABLE ops.Command ADD MaintenanceWindowEndUtc DATETIME2(3) NULL;
IF COL_LENGTH('ops.Command', 'RebootBootIdBefore') IS NULL ALTER TABLE ops.Command ADD RebootBootIdBefore CHAR(32) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_OpsCommand_RiskClass' AND parent_object_id = OBJECT_ID('ops.Command'))
    ALTER TABLE ops.Command ADD CONSTRAINT CK_OpsCommand_RiskClass CHECK (RiskClass IS NULL OR RiskClass BETWEEN 1 AND 4);
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_OpsCommand_Window' AND parent_object_id = OBJECT_ID('ops.Command'))
    ALTER TABLE ops.Command ADD CONSTRAINT CK_OpsCommand_Window CHECK (MaintenanceWindowStartUtc IS NULL OR (MaintenanceWindowEndUtc IS NOT NULL AND MaintenanceWindowEndUtc > MaintenanceWindowStartUtc));
GO

/* ---- Self-approval is refused by the database as well as by the dispatcher ---- */
CREATE OR ALTER TRIGGER ops.trg_CommandApproval_NoSelfApproval ON ops.CommandApproval AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN ops.Command c ON c.CommandId = i.CommandId WHERE i.Approver = c.RequestedBy)
    BEGIN
        THROW 52001, 'A requester cannot approve their own command.', 1;
    END
END;
GO

/* ---- Per-step progress of a command (reboot phases, transfer stages, reset checks) ---- */
IF OBJECT_ID('ops.CommandExecutionStep') IS NULL
CREATE TABLE ops.CommandExecutionStep
(
    CommandId  UNIQUEIDENTIFIER NOT NULL,
    StepNo     SMALLINT         NOT NULL,
    Name       VARCHAR(64)      NOT NULL,
    State      TINYINT          NOT NULL,   -- 1 Pending 2 Running 3 Succeeded 4 Failed 5 Skipped
    StartedUtc DATETIME2(3)     NOT NULL,
    EndedUtc   DATETIME2(3)     NULL,
    Detail     NVARCHAR(500)    NULL,
    CONSTRAINT PK_OpsCommandExecutionStep PRIMARY KEY CLUSTERED (CommandId, StepNo),
    CONSTRAINT FK_OpsCommandExecutionStep_Command FOREIGN KEY (CommandId) REFERENCES ops.Command (CommandId),
    CONSTRAINT CK_OpsCommandExecutionStep_State CHECK (State BETWEEN 1 AND 5)
);
GO

/* ---- File transfer (both directions). RootId names an approved root; a raw path is never stored. ---- */
IF OBJECT_ID('ops.FileTransfer') IS NULL
CREATE TABLE ops.FileTransfer
(
    TransferId      UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_OpsFileTransfer PRIMARY KEY,
    CommandId       UNIQUEIDENTIFIER NOT NULL,
    AtmId           INT              NOT NULL,
    Direction       TINYINT          NOT NULL,   -- 1 ATM to server, 2 server to ATM
    RootId          VARCHAR(50)      NOT NULL,
    RelativeName    NVARCHAR(260)    NOT NULL,
    SizeBytes       BIGINT           NOT NULL,
    ChunkSize       INT              NOT NULL,
    ConfirmedOffset BIGINT           NOT NULL CONSTRAINT DF_OpsFileTransfer_Offset DEFAULT (0),
    Sha256          CHAR(64)         NULL,
    State           TINYINT          NOT NULL CONSTRAINT DF_OpsFileTransfer_State DEFAULT (1),   -- 1 Pending 2 Running 3 Verifying 4 Completed 5 Failed 6 Canceled
    Attempts        INT              NOT NULL CONSTRAINT DF_OpsFileTransfer_Attempts DEFAULT (0),
    BytesPerSecondLimit INT          NULL,
    StartedUtc      DATETIME2(3)     NOT NULL,
    UpdatedUtc      DATETIME2(3)     NOT NULL,
    CompletedUtc    DATETIME2(3)     NULL,
    Error           NVARCHAR(500)    NULL,
    StorageRef      NVARCHAR(200)    NULL,
    Version         INT              NOT NULL CONSTRAINT DF_OpsFileTransfer_Version DEFAULT (1),
    CONSTRAINT FK_OpsFileTransfer_Command FOREIGN KEY (CommandId) REFERENCES ops.Command (CommandId),
    CONSTRAINT FK_OpsFileTransfer_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT CK_OpsFileTransfer_Direction CHECK (Direction IN (1, 2)),
    CONSTRAINT CK_OpsFileTransfer_State CHECK (State BETWEEN 1 AND 6),
    CONSTRAINT CK_OpsFileTransfer_Size CHECK (SizeBytes >= 0 AND ChunkSize > 0 AND ConfirmedOffset BETWEEN 0 AND SizeBytes),
    CONSTRAINT CK_OpsFileTransfer_Hash CHECK (Sha256 IS NULL OR LEN(Sha256) = 64)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OpsFileTransfer_Atm' AND object_id = OBJECT_ID('ops.FileTransfer'))
    CREATE NONCLUSTERED INDEX IX_OpsFileTransfer_Atm ON ops.FileTransfer (AtmId, StartedUtc DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OpsFileTransfer_Open' AND object_id = OBJECT_ID('ops.FileTransfer'))
    CREATE NONCLUSTERED INDEX IX_OpsFileTransfer_Open ON ops.FileTransfer (State, UpdatedUtc) WHERE State IN (1, 2, 3);
GO

/* ---- EJ policy. ej.PolicyRoot is the ONLY place EJ paths are stored. ---- */
IF OBJECT_ID('ej.Policy') IS NULL
CREATE TABLE ej.Policy
(
    ProfileKey         VARCHAR(50)   NOT NULL CONSTRAINT PK_EjPolicy PRIMARY KEY,   -- vendor and ATM profile
    Mode               TINYINT       NOT NULL CONSTRAINT DF_EjPolicy_Mode DEFAULT (0),   -- 0 Off 1 File 2 Stream
    IntervalSeconds    INT           NOT NULL CONSTRAINT DF_EjPolicy_Interval DEFAULT (300),
    QuietSeconds       INT           NOT NULL CONSTRAINT DF_EjPolicy_Quiet DEFAULT (60),
    RecordBoundary     VARCHAR(20)   NOT NULL CONSTRAINT DF_EjPolicy_Boundary DEFAULT ('Line'),
    MaskPan            BIT           NOT NULL CONSTRAINT DF_EjPolicy_Mask DEFAULT (1),
    MaxFileMb          INT           NOT NULL CONSTRAINT DF_EjPolicy_MaxMb DEFAULT (200),
    RetentionDays      INT           NOT NULL CONSTRAINT DF_EjPolicy_Retention DEFAULT (365),
    DeleteSourceAllowed BIT          NOT NULL CONSTRAINT DF_EjPolicy_DelSrc DEFAULT (0),
    UpdatedBy          NVARCHAR(128) NOT NULL,
    UpdatedUtc         DATETIME2(3)  NOT NULL,
    CONSTRAINT CK_EjPolicy_Mode CHECK (Mode IN (0, 1, 2)),
    CONSTRAINT CK_EjPolicy_Interval CHECK (IntervalSeconds BETWEEN 10 AND 86400 AND QuietSeconds BETWEEN 0 AND 3600),
    CONSTRAINT CK_EjPolicy_Boundary CHECK (RecordBoundary IN ('Line', 'Marker')),
    CONSTRAINT CK_EjPolicy_Size CHECK (MaxFileMb BETWEEN 1 AND 4096 AND RetentionDays BETWEEN 1 AND 3650),
    CONSTRAINT CK_EjPolicy_NeverDeleteSource CHECK (DeleteSourceAllowed = 0)   -- this release never deletes the source EJ
);
GO
IF OBJECT_ID('ej.PolicyRoot') IS NULL
CREATE TABLE ej.PolicyRoot
(
    ProfileKey   VARCHAR(50)    NOT NULL,
    RootId       VARCHAR(50)    NOT NULL,
    PathTemplate NVARCHAR(260)  NOT NULL,
    FilePattern  NVARCHAR(100)  NOT NULL,
    CONSTRAINT PK_EjPolicyRoot PRIMARY KEY CLUSTERED (ProfileKey, RootId),
    CONSTRAINT FK_EjPolicyRoot_Policy FOREIGN KEY (ProfileKey) REFERENCES ej.Policy (ProfileKey)
);
GO

/* ---- EJ file metadata ---- */
IF OBJECT_ID('ej.[File]') IS NULL
CREATE TABLE ej.[File]
(
    EjFileId         BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_EjFile PRIMARY KEY,
    AtmId            INT              NOT NULL,
    TerminalId       NVARCHAR(50)     NOT NULL,
    RootId           VARCHAR(50)      NOT NULL,
    SourceFileName   NVARCHAR(260)    NOT NULL,
    SizeBytes        BIGINT           NOT NULL,
    SourceCreatedUtc DATETIME2(3)     NULL,
    SourceModifiedUtc DATETIME2(3)    NULL,
    CollectedUtc     DATETIME2(3)     NOT NULL,
    Sha256           CHAR(64)         NOT NULL,
    TransferState    TINYINT          NOT NULL,   -- 1 Pending 2 Receiving 3 Verifying 4 Stored 5 Failed
    StorageRef       NVARCHAR(200)    NULL,
    KeyId            VARCHAR(50)      NULL,
    Masked           BIT              NOT NULL CONSTRAINT DF_EjFile_Masked DEFAULT (1),
    LastVerifiedUtc  DATETIME2(3)     NULL,
    RetentionUntilUtc DATETIME2(3)    NULL,
    LegalHold        BIT              NOT NULL CONSTRAINT DF_EjFile_Hold DEFAULT (0),
    CONSTRAINT FK_EjFile_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT CK_EjFile_State CHECK (TransferState BETWEEN 1 AND 5),
    CONSTRAINT CK_EjFile_Size CHECK (SizeBytes >= 0),
    CONSTRAINT CK_EjFile_Hash CHECK (LEN(Sha256) = 64),
    CONSTRAINT CK_EjFile_Stored CHECK (TransferState <> 4 OR (StorageRef IS NOT NULL AND KeyId IS NOT NULL)),
    CONSTRAINT UQ_EjFile_Duplicate UNIQUE (AtmId, RootId, SourceFileName, Sha256)   -- the same content is never stored twice
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EjFile_Atm' AND object_id = OBJECT_ID('ej.[File]'))
    CREATE NONCLUSTERED INDEX IX_EjFile_Atm ON ej.[File] (AtmId, SourceModifiedUtc DESC) INCLUDE (SizeBytes, TransferState);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EjFile_Collected' AND object_id = OBJECT_ID('ej.[File]'))
    CREATE NONCLUSTERED INDEX IX_EjFile_Collected ON ej.[File] (CollectedUtc DESC) INCLUDE (AtmId, TransferState);
GO

/* ---- Per-file read position, so collection resumes and rotation is detected ---- */
IF OBJECT_ID('ej.[Checkpoint]') IS NULL
CREATE TABLE ej.[Checkpoint]
(
    AtmId           INT           NOT NULL,
    RootId          VARCHAR(50)   NOT NULL,
    SourceFileName  NVARCHAR(260) NOT NULL,
    FileIdentity    VARCHAR(64)   NOT NULL,   -- volume serial and file id, or the best the agent can read
    PrefixHash      CHAR(64)      NOT NULL,   -- hash of the first bytes; a change means rotation
    ConfirmedOffset BIGINT        NOT NULL,
    LastSequence    BIGINT        NOT NULL,
    UpdatedUtc      DATETIME2(3)  NOT NULL,
    CONSTRAINT PK_EjCheckpoint PRIMARY KEY CLUSTERED (AtmId, RootId, SourceFileName),
    CONSTRAINT FK_EjCheckpoint_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT CK_EjCheckpoint_Offset CHECK (ConfirmedOffset >= 0 AND LastSequence >= 0)
);
GO

/* ---- EJ access audit: append only, hash chained like ops.CommandAudit (application computes the HMAC) ---- */
IF OBJECT_ID('ej.AccessAudit') IS NULL
CREATE TABLE ej.AccessAudit
(
    Seq          BIGINT         NOT NULL CONSTRAINT PK_EjAccessAudit PRIMARY KEY CLUSTERED,
    AtUtc        DATETIME2(3)   NOT NULL,
    Actor        NVARCHAR(128)  NOT NULL,
    Action       VARCHAR(32)    NOT NULL,   -- List Search Download Verify PolicyChange
    EjFileId     BIGINT         NULL,
    AtmId        INT            NULL,
    Reason       NVARCHAR(300)  NULL,
    SourceIp     VARCHAR(45)    NULL,
    PreviousHash CHAR(64)       NOT NULL,
    RowHash      CHAR(64)       NOT NULL,
    CONSTRAINT CK_EjAccessAudit_Action CHECK (Action IN ('List', 'Search', 'Download', 'Verify', 'PolicyChange')),
    CONSTRAINT CK_EjAccessAudit_Download CHECK (Action <> 'Download' OR (Reason IS NOT NULL AND LEN(Reason) >= 5))   -- a download always has a reason
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EjAccessAudit_File' AND object_id = OBJECT_ID('ej.AccessAudit'))
    CREATE NONCLUSTERED INDEX IX_EjAccessAudit_File ON ej.AccessAudit (EjFileId, Seq) WHERE EjFileId IS NOT NULL;
GO

CREATE OR ALTER PROCEDURE ej.usp_AppendAccessAudit
    @Seq BIGINT, @AtUtc DATETIME2(3), @Actor NVARCHAR(128), @Action VARCHAR(32), @EjFileId BIGINT = NULL, @AtmId INT = NULL,
    @Reason NVARCHAR(300) = NULL, @SourceIp VARCHAR(45) = NULL, @PreviousHash CHAR(64), @RowHash CHAR(64), @Appended BIT = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    SET @Appended = 0;
    BEGIN TRAN;
    DECLARE @headSeq BIGINT = 0, @headHash CHAR(64) = REPLICATE('0', 64);
    SELECT TOP (1) @headSeq = Seq, @headHash = RowHash FROM ej.AccessAudit WITH (UPDLOCK, HOLDLOCK) ORDER BY Seq DESC;
    IF @Seq = @headSeq + 1 AND @PreviousHash = @headHash
    BEGIN
        INSERT ej.AccessAudit (Seq, AtUtc, Actor, Action, EjFileId, AtmId, Reason, SourceIp, PreviousHash, RowHash)
        VALUES (@Seq, @AtUtc, @Actor, @Action, @EjFileId, @AtmId, @Reason, @SourceIp, @PreviousHash, @RowHash);
        SET @Appended = 1;
    END
    COMMIT;
END;
GO

/* ---- Permissions. Content access is a separate application permission (Ej.Read); SQL grants metadata only. ---- */
IF DATABASE_PRINCIPAL_ID('ej_reader') IS NULL CREATE ROLE ej_reader;
IF DATABASE_PRINCIPAL_ID('ej_writer') IS NULL CREATE ROLE ej_writer;
GO
GRANT SELECT ON ej.[File] TO ej_reader;
GRANT SELECT ON ej.Policy TO ej_reader;
GRANT SELECT ON ej.PolicyRoot TO ej_reader;
GRANT SELECT, INSERT, UPDATE ON ej.[File] TO ej_writer;
GRANT SELECT, INSERT, UPDATE ON ej.[Checkpoint] TO ej_writer;
GRANT SELECT, INSERT, UPDATE ON ej.Policy TO ej_writer;
GRANT SELECT, INSERT, UPDATE, DELETE ON ej.PolicyRoot TO ej_writer;
GRANT SELECT ON ej.AccessAudit TO ej_writer;
GRANT EXECUTE ON ej.usp_AppendAccessAudit TO ej_writer;
GRANT SELECT ON SCHEMA::ej TO atm360_auditor;
GRANT SELECT, INSERT, UPDATE ON ops.FileTransfer TO atm360_api, atm360_worker, atm360_ingest;
GRANT SELECT, INSERT, UPDATE ON ops.CommandExecutionStep TO atm360_api, atm360_worker, atm360_ingest;
DENY DELETE ON ops.FileTransfer TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON ops.CommandExecutionStep TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON ej.[File] TO ej_writer, ej_reader, atm360_auditor;   -- the purge job runs under its own approved principal
DENY INSERT, UPDATE, DELETE ON ej.AccessAudit TO ej_writer, ej_reader, atm360_auditor, atm360_dba_ops;
GO
