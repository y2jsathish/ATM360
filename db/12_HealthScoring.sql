/*==============================================================================
 ATM360 | Phase 12 | 12_HealthScoring.sql
 ATM health scoring. The tables already exist from Phase 3 (core.ATMHealth,
 core.ATMHealthHistory); this script adds one column so a score can say why it
 is what it is. Additive and re-runnable. Run after 07_Security.sql.
 The health service connects as atm360_worker, which already holds SELECT,
 INSERT and UPDATE on core.ATMHealth, INSERT on core.ATMHealthHistory, SELECT on
 schema core and on schema alr. Nothing is granted here.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF COL_LENGTH('core.ATMHealth', 'ReasonsJson') IS NULL
BEGIN
    /* A JSON array of short sentences ("Heartbeat is late (1.5 min).", "CashEmpty (severity 4) lowers Cash by 25.").
       At most 1000 characters; the service cuts it at an item boundary, never mid-sentence. */
    ALTER TABLE core.ATMHealth ADD ReasonsJson NVARCHAR(1000) NULL;
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_ATMHealth_Reasons' AND parent_object_id = OBJECT_ID('core.ATMHealth'))
    ALTER TABLE core.ATMHealth ADD CONSTRAINT CK_ATMHealth_Reasons CHECK (ReasonsJson IS NULL OR ISJSON(ReasonsJson) = 1);
GO
