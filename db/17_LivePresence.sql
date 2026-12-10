/*==============================================================================
 ATM360 | Phase 15A | 17_LivePresence.sql
 Cluster-wide presence of dashboard connections. Each user-site node holds its own
 connections in memory and, every 30 seconds, reports them with
 core.usp_ReportLiveSessions. The table is the one place an operator can ask
 "who is connected, and to which node", whatever backplane is in use.

 Additive; run after 16_StatusProjection.sql. Re-runnable.
 The user-site login (atm360_api) gets EXECUTE on the procedure and SELECT on the table.
 Rollback: stop reporting (nothing else reads it) and drop the table and procedure.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID(N'core.DashboardSession') IS NULL
BEGIN
    CREATE TABLE core.DashboardSession
    (
        NodeName     NVARCHAR(64)  NOT NULL,
        ConnectionId NVARCHAR(64)  NOT NULL,
        UserName     NVARCHAR(128) NOT NULL,
        ConnectedUtc DATETIME2(3)  NOT NULL,
        LastSeenUtc  DATETIME2(3)  NOT NULL,
        GroupCount   INT           NOT NULL,
        CONSTRAINT PK_DashboardSession PRIMARY KEY CLUSTERED (NodeName, ConnectionId)
    );
    CREATE INDEX IX_DashboardSession_LastSeen ON core.DashboardSession (LastSeenUtc);
END
GO

/* @Json: [{"i":"connectionId","u":"user","c":"2026-12-10T08:00:00Z","g":3}]. Replaces this node's rows with exactly this set, and removes any node's rows
   not refreshed within @StaleAfterSeconds (a crashed node cannot remove its own). */
CREATE OR ALTER PROCEDURE core.usp_ReportLiveSessions
    @NodeName          NVARCHAR(64),
    @Json              NVARCHAR(MAX),
    @StaleAfterSeconds INT = 120,
    @Now               DATETIME2(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF ISJSON(@Json) <> 1 THROW 50041, 'Json is not valid.', 1;
    DECLARE @n DATETIME2(3) = COALESCE(@Now, SYSUTCDATETIME());
    DECLARE @s TABLE (ConnectionId NVARCHAR(64) NOT NULL PRIMARY KEY, UserName NVARCHAR(128) NOT NULL, ConnectedUtc DATETIME2(3) NOT NULL, GroupCount INT NOT NULL);
    INSERT @s SELECT x.i, LEFT(x.u, 128), x.c, x.g FROM OPENJSON(@Json) WITH (i NVARCHAR(64) '$.i', u NVARCHAR(128) '$.u', c DATETIME2(3) '$.c', g INT '$.g') x;
    BEGIN TRAN;
    DELETE d FROM core.DashboardSession d WHERE d.NodeName = @NodeName AND NOT EXISTS (SELECT 1 FROM @s s WHERE s.ConnectionId = d.ConnectionId);
    UPDATE d SET UserName = s.UserName, GroupCount = s.GroupCount, LastSeenUtc = @n
    FROM core.DashboardSession d JOIN @s s ON s.ConnectionId = d.ConnectionId WHERE d.NodeName = @NodeName;
    INSERT core.DashboardSession (NodeName, ConnectionId, UserName, ConnectedUtc, LastSeenUtc, GroupCount)
    SELECT @NodeName, s.ConnectionId, s.UserName, s.ConnectedUtc, @n, s.GroupCount FROM @s s
    WHERE NOT EXISTS (SELECT 1 FROM core.DashboardSession d WHERE d.NodeName = @NodeName AND d.ConnectionId = s.ConnectionId);
    DELETE FROM core.DashboardSession WHERE LastSeenUtc < DATEADD(SECOND, -@StaleAfterSeconds, @n);
    COMMIT;
END
GO

IF DATABASE_PRINCIPAL_ID('atm360_api') IS NOT NULL
BEGIN
    GRANT EXECUTE ON OBJECT::core.usp_ReportLiveSessions TO atm360_api;
    GRANT SELECT ON core.DashboardSession TO atm360_api;
END
GO
PRINT 'Phase 15A applied.';
GO
