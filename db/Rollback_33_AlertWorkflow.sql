/*==============================================================================
 ATM360 | G-05 | Rollback_33_AlertWorkflow.sql
 Removes assignment and comments. Switch the API back to the release before the G-05 one first (or leave it: it answers 503 on those routes).
 Refuses to drop alr.AlertComments while it holds rows unless @Force = 1 (export first). History rows with actions 11..13 stay (they are an audit trail).
 NOT run anywhere yet.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
DECLARE @Force BIT = 0;
IF OBJECT_ID('alr.AlertComments') IS NOT NULL
BEGIN
    DECLARE @n BIGINT; EXEC sp_executesql N'SELECT @n = COUNT_BIG(*) FROM alr.AlertComments', N'@n BIGINT OUTPUT', @n OUTPUT;
    IF @n > 0 AND @Force = 0 THROW 53010, 'alr.AlertComments holds comments. Export them, then set @Force = 1.', 1;
    DROP TABLE alr.AlertComments;
END
IF COL_LENGTH('alr.Alerts', 'AssignedTo') IS NOT NULL ALTER TABLE alr.Alerts DROP COLUMN AssignedTo, AssignedUtc;
GO
