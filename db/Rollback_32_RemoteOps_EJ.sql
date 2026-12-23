/*==============================================================================
 ATM360 | Phase 20 | Rollback_32_RemoteOps_EJ.sql
 Returns the database to the schema before 32_RemoteOps_EJ.sql. Turn the Phase 20 features
 off first (Ej:Enabled=false, no Phase 20 command types enabled). Existing Phase 17 tables and data are untouched.
 Refuses to drop a table that holds rows unless @Force = 1 (export first). NOT run anywhere yet.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
DECLARE @Force BIT = 0;   -- set to 1 only after exporting the data you want to keep
DECLARE @t TABLE (n SYSNAME, c BIGINT);
IF OBJECT_ID('ops.FileTransfer') IS NOT NULL EXEC ('INSERT @t SELECT ''ops.FileTransfer'', COUNT_BIG(*) FROM ops.FileTransfer');
IF OBJECT_ID('ops.CommandExecutionStep') IS NOT NULL EXEC ('INSERT @t SELECT ''ops.CommandExecutionStep'', COUNT_BIG(*) FROM ops.CommandExecutionStep');
IF OBJECT_ID('ej.[File]') IS NOT NULL EXEC ('INSERT @t SELECT ''ej.File'', COUNT_BIG(*) FROM ej.[File]');
IF OBJECT_ID('ej.AccessAudit') IS NOT NULL EXEC ('INSERT @t SELECT ''ej.AccessAudit'', COUNT_BIG(*) FROM ej.AccessAudit');
IF @Force = 0 AND EXISTS (SELECT 1 FROM @t WHERE c > 0)
    THROW 52010, 'Phase 20 tables hold data. Export it, then set @Force = 1.', 1;

IF OBJECT_ID('ej.usp_AppendAccessAudit') IS NOT NULL DROP PROCEDURE ej.usp_AppendAccessAudit;
IF OBJECT_ID('ej.AccessAudit') IS NOT NULL DROP TABLE ej.AccessAudit;
IF OBJECT_ID('ej.[Checkpoint]') IS NOT NULL DROP TABLE ej.[Checkpoint];
IF OBJECT_ID('ej.[File]') IS NOT NULL DROP TABLE ej.[File];
IF OBJECT_ID('ej.PolicyRoot') IS NOT NULL DROP TABLE ej.PolicyRoot;
IF OBJECT_ID('ej.Policy') IS NOT NULL DROP TABLE ej.Policy;
IF OBJECT_ID('ops.FileTransfer') IS NOT NULL DROP TABLE ops.FileTransfer;
IF OBJECT_ID('ops.CommandExecutionStep') IS NOT NULL DROP TABLE ops.CommandExecutionStep;
IF OBJECT_ID('ops.trg_CommandApproval_NoSelfApproval') IS NOT NULL DROP TRIGGER ops.trg_CommandApproval_NoSelfApproval;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_OpsCommand_RiskClass') ALTER TABLE ops.Command DROP CONSTRAINT CK_OpsCommand_RiskClass;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_OpsCommand_Window') ALTER TABLE ops.Command DROP CONSTRAINT CK_OpsCommand_Window;
IF COL_LENGTH('ops.Command', 'RiskClass') IS NOT NULL ALTER TABLE ops.Command DROP COLUMN RiskClass;
IF COL_LENGTH('ops.Command', 'MaintenanceWindowStartUtc') IS NOT NULL ALTER TABLE ops.Command DROP COLUMN MaintenanceWindowStartUtc;
IF COL_LENGTH('ops.Command', 'MaintenanceWindowEndUtc') IS NOT NULL ALTER TABLE ops.Command DROP COLUMN MaintenanceWindowEndUtc;
IF COL_LENGTH('ops.Command', 'RebootBootIdBefore') IS NOT NULL ALTER TABLE ops.Command DROP COLUMN RebootBootIdBefore;
IF DATABASE_PRINCIPAL_ID('ej_reader') IS NOT NULL DROP ROLE ej_reader;
IF DATABASE_PRINCIPAL_ID('ej_writer') IS NOT NULL DROP ROLE ej_writer;
IF SCHEMA_ID('ej') IS NOT NULL DROP SCHEMA ej;
GO
