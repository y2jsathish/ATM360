/*==============================================================================
 ATM360 | DEV server package | Enable-StatusProjection.sql
 Makes the status projection engine the single writer of ATM status (cfg Status.ProjectionEngine = 1).
 Without this, the ingest path and the engine both write Connectivity / Operational and the dashboard flaps between two answers
 (seen in the first end-to-end run: InService <-> Degraded every few seconds). The engine logs a warning at start-up while it is 0.
 Idempotent. Run once after the database scripts, with sqlcmd -I.   Variables: DatabaseName
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
USE [$(DatabaseName)];
GO
UPDATE cfg.Configuration SET ConfigValue = N'1' WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine' AND ConfigValue <> N'1';
IF @@ROWCOUNT > 0 PRINT 'Status.ProjectionEngine set to 1.' ELSE PRINT 'Status.ProjectionEngine already 1 (or the key is missing: run db/16_StatusProjection.sql).';
IF NOT EXISTS (SELECT 1 FROM cfg.Configuration WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine' AND ConfigValue = N'1') THROW 50200, 'Status.ProjectionEngine is not 1.', 1;
GO
