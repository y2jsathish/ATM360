/*==============================================================================
 ATM360 | Phase 17 | 18_RemoteOperations.sql
 Remote operations control plane: the command queue, approvals, the tamper-evident
 command audit chain and the signing-key list. Additive; run after 17_LivePresence.sql.
 Re-runnable: every object is created only if missing.

 Nothing here switches a feature on. The application's RemoteOperations:Enabled
 setting is false by default and no command type is enabled until it is listed.

 What is NOT in this script, on purpose:
   - Private signing keys. The gateway holds them in the Windows certificate store
     or an HSM; ops.SigningKey keeps public keys and dates only.
   - The audit HMAC key. The chain hash is an HMAC computed by the application with a
     key the database never sees, so a database administrator cannot repair the chain
     after editing a row. SQL can only check that the rows still link (see
     ops.usp_VerifyCommandAuditLinks); the application verifies the hashes.
   - Any financial or customer function. Command types are an allow-list in code
     (CommandCatalogue); the database stores what the application accepted.
 No secrets, no card data and no account data are stored. Parameters are a small
 JSON object of allow-listed names and values.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
IF SCHEMA_ID('ops') IS NULL EXEC ('CREATE SCHEMA ops AUTHORIZATION dbo');   -- remote operations
GO

IF OBJECT_ID('ops.Command') IS NULL
CREATE TABLE ops.Command
(
    CommandId        UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_OpsCommand PRIMARY KEY NONCLUSTERED,
    CommandSeq       BIGINT IDENTITY(1,1) NOT NULL,
    CorrelationId    UNIQUEIDENTIFIER NOT NULL,
    RequestedBy      NVARCHAR(128)    NOT NULL,
    IdempotencyKey   NVARCHAR(100)    NOT NULL,
    RequestHash      CHAR(64)         NOT NULL,
    AtmId            INT              NOT NULL,
    TerminalId       NVARCHAR(50)     NOT NULL,
    Region           NVARCHAR(50)     NOT NULL,
    VendorType       TINYINT          NOT NULL,
    CommandType      VARCHAR(64)      NOT NULL,
    RiskLevel        TINYINT          NOT NULL,
    ParametersJson   NVARCHAR(1000)   NOT NULL CONSTRAINT DF_OpsCommand_Params DEFAULT (N'{}'),
    Reason           NVARCHAR(500)    NOT NULL,
    ChangeTicket     NVARCHAR(100)    NULL,
    CreatedUtc       DATETIME2(3)     NOT NULL,
    ExpiresUtc       DATETIME2(3)     NOT NULL,
    State            TINYINT          NOT NULL CONSTRAINT DF_OpsCommand_State DEFAULT (1),   -- 1 Pending 2 Accepted 3 Executing 4 Completed 5 Failed 6 Canceled 7 TimedOut
    StateChangedUtc  DATETIME2(3)     NOT NULL,
    ApprovalsRequired TINYINT         NOT NULL,
    EmergencyOverride BIT             NOT NULL CONSTRAINT DF_OpsCommand_Emergency DEFAULT (0),
    OverrideBy       NVARCHAR(128)    NULL,
    OverrideReason   NVARCHAR(500)    NULL,
    DeliveryAttempts INT              NOT NULL CONSTRAINT DF_OpsCommand_Attempts DEFAULT (0),
    NextDeliveryUtc  DATETIME2(3)     NULL,
    LeaseUntilUtc    DATETIME2(3)     NULL,
    ExecutionStartedUtc DATETIME2(3)  NULL,
    Result           NVARCHAR(1000)   NULL,
    Error            NVARCHAR(1000)   NULL,
    Version          INT              NOT NULL CONSTRAINT DF_OpsCommand_Version DEFAULT (1),   -- optimistic concurrency, incremented by the application
    CONSTRAINT FK_OpsCommand_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT CK_OpsCommand_State CHECK (State BETWEEN 1 AND 7),
    CONSTRAINT CK_OpsCommand_Level CHECK (RiskLevel BETWEEN 1 AND 3),
    CONSTRAINT CK_OpsCommand_Params CHECK (ISJSON(ParametersJson) = 1),
    CONSTRAINT CK_OpsCommand_Approvals CHECK (ApprovalsRequired <= 10),
    -- Level 2 needs at least one approval and Level 3 at least two, whatever the application sends.
    CONSTRAINT CK_OpsCommand_ApprovalFloor CHECK ((RiskLevel = 1) OR (RiskLevel = 2 AND ApprovalsRequired >= 1) OR (RiskLevel = 3 AND ApprovalsRequired >= 2)),
    CONSTRAINT CK_OpsCommand_Override CHECK (EmergencyOverride = 0 OR (OverrideBy IS NOT NULL AND OverrideReason IS NOT NULL AND LEN(OverrideReason) >= 10))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_OpsCommand_Idempotency' AND object_id = OBJECT_ID('ops.Command'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_OpsCommand_Idempotency ON ops.Command (RequestedBy, IdempotencyKey);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'CX_OpsCommand_Seq' AND object_id = OBJECT_ID('ops.Command'))
    CREATE UNIQUE CLUSTERED INDEX CX_OpsCommand_Seq ON ops.Command (CommandSeq);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OpsCommand_Terminal_Open' AND object_id = OBJECT_ID('ops.Command'))
    CREATE NONCLUSTERED INDEX IX_OpsCommand_Terminal_Open ON ops.Command (TerminalId, State) INCLUDE (CreatedUtc, ExpiresUtc, NextDeliveryUtc, LeaseUntilUtc) WHERE State IN (1, 2, 3);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OpsCommand_Atm' AND object_id = OBJECT_ID('ops.Command'))
    CREATE NONCLUSTERED INDEX IX_OpsCommand_Atm ON ops.Command (AtmId, CreatedUtc DESC) INCLUDE (CommandType, State);
GO

IF OBJECT_ID('ops.CommandApproval') IS NULL
CREATE TABLE ops.CommandApproval
(
    CommandId   UNIQUEIDENTIFIER NOT NULL,
    Approver    NVARCHAR(128)    NOT NULL,
    ApprovedUtc DATETIME2(3)     NOT NULL,
    Comment     NVARCHAR(300)    NULL,
    CONSTRAINT PK_OpsCommandApproval PRIMARY KEY CLUSTERED (CommandId, Approver),   -- one approval per person per command
    CONSTRAINT FK_OpsCommandApproval_Command FOREIGN KEY (CommandId) REFERENCES ops.Command (CommandId)
);
GO

/* Tamper-evident audit of everything the control plane does. Append only, through ops.usp_AppendCommandAudit. */
IF OBJECT_ID('ops.CommandAudit') IS NULL
CREATE TABLE ops.CommandAudit
(
    Seq           BIGINT           NOT NULL CONSTRAINT PK_OpsCommandAudit PRIMARY KEY CLUSTERED,
    AtUtc         DATETIME2(3)     NOT NULL,
    Action        VARCHAR(64)      NOT NULL,
    Actor         NVARCHAR(128)    NOT NULL,
    ActorType     VARCHAR(16)      NOT NULL,
    CorrelationId UNIQUEIDENTIFIER NOT NULL,
    CommandId     UNIQUEIDENTIFIER NULL,
    TerminalId    NVARCHAR(50)     NULL,
    Detail        NVARCHAR(2000)   NULL,
    SourceIp      VARCHAR(45)      NULL,
    PreviousHash  CHAR(64)         NOT NULL,
    RowHash       CHAR(64)         NOT NULL,
    CONSTRAINT CK_OpsCommandAudit_ActorType CHECK (ActorType IN ('User','Service','Agent','System'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OpsCommandAudit_Command' AND object_id = OBJECT_ID('ops.CommandAudit'))
    CREATE NONCLUSTERED INDEX IX_OpsCommandAudit_Command ON ops.CommandAudit (CommandId, Seq) WHERE CommandId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OpsCommandAudit_Action' AND object_id = OBJECT_ID('ops.CommandAudit'))
    CREATE NONCLUSTERED INDEX IX_OpsCommandAudit_Action ON ops.CommandAudit (Action, AtUtc);
GO

/* Public keys the agents trust to verify signed commands. Private keys never enter the database. */
IF OBJECT_ID('ops.SigningKey') IS NULL
CREATE TABLE ops.SigningKey
(
    KeyId        VARCHAR(50)    NOT NULL CONSTRAINT PK_OpsSigningKey PRIMARY KEY,
    Algorithm    VARCHAR(20)    NOT NULL CONSTRAINT DF_OpsSigningKey_Alg DEFAULT ('ECDSA-P256'),
    PublicKeySpki VARBINARY(200) NOT NULL,
    NotBeforeUtc DATETIME2(3)   NOT NULL,
    RetiredUtc   DATETIME2(3)   NULL,          -- set when the key is withdrawn; agents stop accepting it once they pick up the list
    CreatedBy    NVARCHAR(128)  NOT NULL,
    CONSTRAINT CK_OpsSigningKey_Alg CHECK (Algorithm = 'ECDSA-P256')
);
GO

/* Appends one audit row if, and only if, it follows the current head. The application computes the hashes (HMAC with a key held outside the database)
   and retries on @Appended = 0. Serialised by the head lock, so two nodes cannot both extend the same row. */
CREATE OR ALTER PROCEDURE ops.usp_AppendCommandAudit
    @Seq BIGINT, @AtUtc DATETIME2(3), @Action VARCHAR(64), @Actor NVARCHAR(128), @ActorType VARCHAR(16),
    @CorrelationId UNIQUEIDENTIFIER, @CommandId UNIQUEIDENTIFIER = NULL, @TerminalId NVARCHAR(50) = NULL,
    @Detail NVARCHAR(2000) = NULL, @SourceIp VARCHAR(45) = NULL, @PreviousHash CHAR(64), @RowHash CHAR(64),
    @Appended BIT = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    SET @Appended = 0;
    BEGIN TRAN;
    DECLARE @headSeq BIGINT = 0, @headHash CHAR(64) = REPLICATE('0', 64);
    SELECT TOP (1) @headSeq = Seq, @headHash = RowHash FROM ops.CommandAudit WITH (UPDLOCK, HOLDLOCK) ORDER BY Seq DESC;
    IF @Seq = @headSeq + 1 AND @PreviousHash = @headHash
    BEGIN
        INSERT ops.CommandAudit (Seq, AtUtc, Action, Actor, ActorType, CorrelationId, CommandId, TerminalId, Detail, SourceIp, PreviousHash, RowHash)
        VALUES (@Seq, @AtUtc, @Action, @Actor, @ActorType, @CorrelationId, @CommandId, @TerminalId, @Detail, @SourceIp, @PreviousHash, @RowHash);
        SET @Appended = 1;
    END
    COMMIT;
END;
GO

/* Structural check only: every row's PreviousHash equals the previous row's RowHash and there are no gaps. Returns the bad rows (none when intact).
   The full check, which recomputes each HMAC, is HashChainAuditService.VerifyAsync in the application. */
CREATE OR ALTER PROCEDURE ops.usp_VerifyCommandAuditLinks
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.Seq, CASE WHEN a.Seq = 1 AND a.PreviousHash <> REPLICATE('0', 64) THEN 'BadGenesis'
                       WHEN p.Seq IS NULL AND a.Seq > 1 THEN 'MissingPredecessor'
                       ELSE 'BrokenLink' END AS Problem
    FROM ops.CommandAudit a
    LEFT JOIN ops.CommandAudit p ON p.Seq = a.Seq - 1
    WHERE (a.Seq = 1 AND a.PreviousHash <> REPLICATE('0', 64))
       OR (a.Seq > 1 AND (p.Seq IS NULL OR p.RowHash <> a.PreviousHash));
END;
GO

/* Permissions. Least privilege, and the audit chain is append only for everyone. */
GRANT SELECT ON SCHEMA::ops TO atm360_api, atm360_worker, atm360_auditor;
GRANT SELECT, INSERT, UPDATE ON ops.Command TO atm360_api, atm360_worker;               -- operator side: submit, approve, cancel, sweep
GRANT SELECT, INSERT ON ops.CommandApproval TO atm360_api;
GRANT SELECT, UPDATE ON ops.Command TO atm360_ingest;                                  -- agent side: lease, accept, report (the gateway code limits it to the caller's terminal)
GRANT SELECT ON ops.SigningKey TO atm360_ingest;
GRANT INSERT, UPDATE ON ops.SigningKey TO atm360_dba_ops;
GRANT EXECUTE ON ops.usp_AppendCommandAudit TO atm360_api, atm360_worker, atm360_ingest;
GRANT EXECUTE ON ops.usp_VerifyCommandAuditLinks TO atm360_auditor, atm360_dba_ops, atm360_worker;
DENY DELETE ON ops.Command TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY DELETE ON ops.CommandApproval TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY INSERT, UPDATE, DELETE ON ops.CommandAudit TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
GO
