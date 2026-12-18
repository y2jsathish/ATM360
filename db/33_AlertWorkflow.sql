/*==============================================================================
 ATM360 | G-05 | 33_AlertWorkflow.sql
 Alert assignment and investigation comments. Additive and re-runnable.
   * alr.Alerts gets two NULLable columns (AssignedTo, AssignedUtc). No default, no rewrite of existing rows.
   * alr.AlertComments: new table. No foreign key to alr.Alerts ON PURPOSE: the retention job deletes archived alerts and a foreign key would make that job fail.
     Comments of archived alerts therefore stay until a retention step for them is approved (not part of this script).
   * ref.AlertAction gets 11 Assigned, 12 Unassigned, 13 Commented, so assignment and comments land in alr.AlertHistory like every other change.
   * atm360_api gets INSERT on alr.AlertComments (SELECT already comes from its schema-level grant). It gets nothing else.
 Apply to a COPY of the lab database first. Apply it BEFORE the API release that uses it is switched on: the older API ignores the new columns, the newer API answers
 503 with a clear message on the assignment and comment routes until this script has run (the rest of the alert API keeps working either way).
 Rollback: Rollback_33_AlertWorkflow.sql. NOT run on any SQL Server by the environment that wrote it.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
IF COL_LENGTH('alr.Alerts', 'AssignedTo') IS NULL
    ALTER TABLE alr.Alerts ADD AssignedTo NVARCHAR(256) NULL, AssignedUtc DATETIME2(3) NULL;
GO
IF OBJECT_ID('alr.AlertComments') IS NULL
BEGIN
    CREATE TABLE alr.AlertComments
    (
        CommentId  BIGINT IDENTITY(1,1) NOT NULL,
        AlertId    BIGINT        NOT NULL,   -- logical reference to alr.Alerts (no FK, see above)
        CreatedUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_AlertComments_Created DEFAULT (SYSUTCDATETIME()),
        Author     NVARCHAR(256) NOT NULL,
        Kind       VARCHAR(16)   NOT NULL,   -- Comment | ResolutionNote
        Body       NVARCHAR(2000) NOT NULL,
        CONSTRAINT PK_AlertComments PRIMARY KEY CLUSTERED (CommentId),
        CONSTRAINT CK_AlertComments_Kind CHECK (Kind IN ('Comment', 'ResolutionNote')),
        CONSTRAINT CK_AlertComments_Body CHECK (LEN(Body) > 0)
    );
    CREATE NONCLUSTERED INDEX IX_AlertComments_Alert ON alr.AlertComments (AlertId, CreatedUtc);
END
GO
MERGE ref.AlertAction AS t USING (VALUES (11, 'Assigned'), (12, 'Unassigned'), (13, 'Commented')) AS s (Value, Name) ON t.Value = s.Value
WHEN NOT MATCHED THEN INSERT (Value, Name) VALUES (s.Value, s.Name);
GO
IF DATABASE_PRINCIPAL_ID('atm360_api') IS NOT NULL GRANT INSERT ON alr.AlertComments TO atm360_api;
GO
PRINT '33_AlertWorkflow.sql: done.';
