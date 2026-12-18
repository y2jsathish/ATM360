# Phase 20: Database schema proposal (NOT APPLIED, awaiting approval)

Script to be added after approval: `db/32_RemoteOps_EJ.sql` (idempotent, `IF OBJECT_ID ... IS NULL`, same style as `db/18`). Nothing is created by this document.

## 1. Reuse, do not duplicate

| Requested entity | Decision |
|---|---|
| RemoteOperation | **Reuse `ops.Command`** |
| RemoteOperationApproval | **Reuse `ops.CommandApproval`** |
| RemoteOperationAudit | **Reuse `ops.CommandAudit`** (hash chain) |
| RemoteOperationExecution | **New** `ops.CommandExecutionStep` (per-step progress, needed for reboot and transfer) |
| FileTransfer | **New** `ops.FileTransfer` |
| EJFileMetadata | **New** `ej.File` |
| EJTransferCheckpoint | **New** `ej.Checkpoint` |
| EJCollectionPolicy | **New** `ej.Policy` and `ej.PolicyRoot` |
| EJAccessAudit | **New** `ej.AccessAudit` (hash-chained like ops) |

## 2. Changes to existing tables (additive only)

`ops.Command`: add nullable `MaintenanceWindowStartUtc`, `MaintenanceWindowEndUtc DATETIME2(3)`, `RiskClass TINYINT NULL` (1 Low, 2 Medium, 3 High, 4 Critical, derived by the application), `RebootBootIdBefore CHAR(32) NULL`. `ParametersJson` stays NVARCHAR(1000). No change to the `RiskLevel BETWEEN 1 AND 3` constraint. Add constraint: `CK_OpsCommand_NoSelfApprove` is not possible on one table, so enforce in `ops.usp_ApproveCommand` (new) and by a CHECK-like trigger on `ops.CommandApproval` rejecting `Approver = Command.RequestedBy`. Existing rows are unaffected (new columns nullable).

## 3. New tables

```
ops.CommandExecutionStep(CommandId, StepNo SMALLINT, Name VARCHAR(64), State TINYINT, StartedUtc, EndedUtc NULL, Detail NVARCHAR(500) NULL)  PK(CommandId, StepNo)  FK ops.Command

ops.FileTransfer(TransferId UNIQUEIDENTIFIER PK, CommandId FK ops.Command, AtmId FK core.ATM, Direction TINYINT /*1 ATM->Server 2 Server->ATM*/,
  RootId VARCHAR(50) /*path identifier, never a raw path*/, RelativeName NVARCHAR(260), SizeBytes BIGINT, ChunkSize INT, ConfirmedOffset BIGINT,
  Sha256 CHAR(64) NULL, State TINYINT, Attempts INT, BytesPerSecondLimit INT NULL, StartedUtc, UpdatedUtc, CompletedUtc NULL, Error NVARCHAR(500) NULL,
  StorageRef NVARCHAR(200) NULL, Version INT)   IX(AtmId, StartedUtc DESC), IX(State) WHERE State IN open

ej.Policy(ProfileKey VARCHAR(50) PK /*vendor+profile*/, Mode TINYINT /*0 Off 1 File 2 Stream*/, IntervalSeconds INT, QuietSeconds INT,
  RecordBoundary VARCHAR(20), MaskPan BIT DEFAULT 1, MaxFileMb INT, RetentionDays INT, DeleteSourceAllowed BIT DEFAULT 0 /*constraint: always 0 in this release*/, UpdatedBy, UpdatedUtc)
ej.PolicyRoot(ProfileKey FK, RootId VARCHAR(50), PathTemplate NVARCHAR(260), FilePattern NVARCHAR(100), PRIMARY KEY(ProfileKey, RootId))   -- the ONLY place EJ paths live

ej.File(EjFileId BIGINT IDENTITY PK, AtmId FK, TerminalId, RootId, SourceFileName NVARCHAR(260), SizeBytes, SourceCreatedUtc, SourceModifiedUtc, CollectedUtc,
  Sha256 CHAR(64), TransferState TINYINT, StorageRef NVARCHAR(200), KeyId VARCHAR(50), Masked BIT, LastVerifiedUtc NULL, RetentionUntilUtc NULL, LegalHold BIT DEFAULT 0)
  UNIQUE(AtmId, RootId, SourceFileName, Sha256)  -- duplicate detection;  IX(AtmId, SourceModifiedUtc DESC), IX(CollectedUtc)

ej.Checkpoint(AtmId, RootId, SourceFileName, FileIdentity VARCHAR(64), PrefixHash CHAR(64), ConfirmedOffset BIGINT, LastSequence BIGINT, UpdatedUtc)  PK(AtmId, RootId, SourceFileName)

ej.AccessAudit(Seq BIGINT PK, AtUtc, Actor, Action VARCHAR(32) /*List Search Download Verify PolicyChange*/, EjFileId NULL, AtmId NULL, Reason NVARCHAR(300), SourceIp, PreviousHash, RowHash)
```
Schema `ej` is new (`CREATE SCHEMA ej AUTHORIZATION dbo`). Stream batches are **not** stored in SQL; only the checkpoint is.

## 4. Permissions

New database roles `ej_reader` (SELECT on `ej.File`, `ej.Policy*`, no content), `ej_writer` (the API service account: INSERT/UPDATE on `ej.*`, EXEC on audit proc), `ops_executor` unchanged. No role gets UPDATE or DELETE on `ej.AccessAudit` or `ops.CommandAudit`. Application permission `Ej.Read` (content download) is separate from the Viewer/Operator/Supervisor/Administrator ladder and is granted by Entra group. DEV only: the DEV token is not given `Ej.Read` by default.

## 5. Retention

`ej.File.RetentionUntilUtc` set from `ej.Policy.RetentionDays`; a purge job (disabled by default, own approval, never touches source EJ on the ATM) removes repository blobs then marks the row. `LegalHold` blocks purge. `ops.FileTransfer` kept 13 months. `ej.AccessAudit` kept 7 years (adjust to your policy).

## 6. Migration plan

1. Take a backup, apply `db/32_RemoteOps_EJ.sql` in DEV in one transaction per section (it is idempotent and additive). 2. Run `db/99_Validate.sql` extended with table and constraint checks. 3. Deploy API and agent with Phase 20 features off (`RemoteOperations:EnabledCommandTypes` stays empty, `Ej:Enabled=false`). 4. Enable per ATM profile.

## 7. Rollback plan

Feature flags off first (no data loss). Then `db/32_Rollback.sql`: drop `ej.*` and new `ops.*` tables (only if empty or after export), drop the four added `ops.Command` columns. Existing Phase 17 tables and data are untouched, so rollback returns to the current schema. Restore from the pre-migration backup if anything beyond that is needed.

## 8. Not decided here

Encryption key custody (DPAPI for DEV, Key Vault or HSM for production) and PAN masking policy need your security and compliance owners.
