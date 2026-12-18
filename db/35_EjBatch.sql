/*==============================================================================
 ATM360 | Phase 20 | 35_EjBatch.sql
 One row per stored EJ streaming batch (ej.Batch). Additive; run after 34_CashProvenance.sql.
 Re-runnable: created only if missing. Rollback: Rollback_35_EjBatch.sql.

 Why: ej.File describes whole files; streaming stores ordered batches. This table is the per-batch index used for
 duplicate rejection, gap detection, verification and download. Approved on the decision card in the Phase 20 thread.
 It holds metadata and a storage reference only: never EJ content, never keys, never paths.
 STATUS: written without access to a SQL Server. Not yet applied or run anywhere.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
IF OBJECT_ID('ej.Batch') IS NULL
CREATE TABLE ej.Batch
(
    EjBatchId     BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_EjBatch PRIMARY KEY,
    AtmId         INT           NOT NULL,
    TerminalId    NVARCHAR(50)  NOT NULL,
    RootId        VARCHAR(50)   NOT NULL,
    SourceFileName NVARCHAR(260) NOT NULL,
    Epoch         BIGINT        NOT NULL,
    Sequence      BIGINT        NOT NULL,
    StartOffset   BIGINT        NOT NULL,
    EndOffset     BIGINT        NOT NULL,
    Sha256        CHAR(64)      NOT NULL,   -- of the plaintext batch, checked on receipt
    Masked        BIT           NOT NULL,
    BlobId        NVARCHAR(300) NOT NULL,   -- id of the encrypted blob; the blob id is also the AES-GCM associated data
    KeyId         VARCHAR(50)   NOT NULL,
    GapBefore     BIT           NOT NULL CONSTRAINT DF_EjBatch_Gap DEFAULT (0),
    ReceivedUtc   DATETIME2(3)  NOT NULL,
    CONSTRAINT FK_EjBatch_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT CK_EjBatch_Range CHECK (Sequence > 0 AND StartOffset >= 0 AND EndOffset >= StartOffset),
    CONSTRAINT CK_EjBatch_Hash CHECK (LEN(Sha256) = 64),
    CONSTRAINT UQ_EjBatch_Sequence UNIQUE (AtmId, RootId, SourceFileName, Sequence)   -- a sequence is stored once; the database is the final duplicate guard
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EjBatch_Received' AND object_id = OBJECT_ID('ej.Batch'))
    CREATE NONCLUSTERED INDEX IX_EjBatch_Received ON ej.Batch (AtmId, ReceivedUtc DESC) INCLUDE (RootId, SourceFileName, Sequence);
GO
IF DATABASE_PRINCIPAL_ID('ej_reader') IS NOT NULL GRANT SELECT ON ej.Batch TO ej_reader;
IF DATABASE_PRINCIPAL_ID('ej_writer') IS NOT NULL GRANT SELECT, INSERT ON ej.Batch TO ej_writer;
IF DATABASE_PRINCIPAL_ID('atm360_auditor') IS NOT NULL GRANT SELECT ON ej.Batch TO atm360_auditor;
IF DATABASE_PRINCIPAL_ID('ej_writer') IS NOT NULL DENY UPDATE, DELETE ON ej.Batch TO ej_writer;   -- batches are immutable; purge runs under its own approved principal
GO
