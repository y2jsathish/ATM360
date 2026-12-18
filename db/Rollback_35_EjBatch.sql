/*==============================================================================
 ATM360 | Phase 20 | Rollback_35_EjBatch.sql
 Drops ej.Batch. Turn Ej:Enabled off first. Refuses when the table holds rows unless @Force = 1 (export first).
 The encrypted blobs on disk are not touched. NOT run anywhere yet.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
DECLARE @Force BIT = 0;
IF @Force = 0 AND OBJECT_ID('ej.Batch') IS NOT NULL AND EXISTS (SELECT 1 FROM ej.Batch)
    THROW 52011, 'ej.Batch holds data. Export it, then set @Force = 1.', 1;
IF OBJECT_ID('ej.Batch') IS NOT NULL DROP TABLE ej.Batch;
GO
