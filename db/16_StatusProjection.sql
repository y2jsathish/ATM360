/*==============================================================================
 ATM360 | Phase 9C | 16_StatusProjection.sql
 Database side of the status projection engine (ATM360.StatusProjection).
 The engine reads facts and decides each ATM's Connectivity and Operational
 state in code; this script gives it a safe, set-based way to write them and a
 history of every transition.

   * core.ATMStatusHistory   one row per transition (retained 90 days by default)
   * core.vw_ATMStatus       the Phase 2 "ATMStatus" read model over core.ATM
   * core.usp_ApplyAtmStatusBatch   writes a page of results, only what changed,
                                    and records the transitions
   * core.usp_PurgeAtmStatusHistory the engine's hourly retention step
   * cfg Status.ProjectionEngine    1 when the engine owns status. While it is 1,
                                    the ingest path no longer refreshes status
                                    itself (the Phase 16 sweep must be off).

 Additive; run after 15_StatusDerivation.sql. Re-runnable.
 Rollback: set Status.ProjectionEngine to 0, disable StatusProjection, enable
 StatusDerivation (Phase 16). Nothing here is dropped by a rollback.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID(N'core.ATMStatusHistory') IS NULL
BEGIN
    CREATE TABLE core.ATMStatusHistory
    (
        HistoryId            BIGINT IDENTITY(1,1) NOT NULL,
        AtmId                INT           NOT NULL,
        ChangedUtc           DATETIME2(3)  NOT NULL,
        PreviousConnectivity TINYINT       NOT NULL,
        Connectivity         TINYINT       NOT NULL,
        PreviousOperational  TINYINT       NOT NULL,
        Operational          TINYINT       NOT NULL,
        Reason               NVARCHAR(200) NULL,
        CONSTRAINT PK_ATMStatusHistory PRIMARY KEY CLUSTERED (HistoryId),
        CONSTRAINT FK_ATMStatusHistory_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
        CONSTRAINT FK_ATMStatusHistory_Conn FOREIGN KEY (Connectivity) REFERENCES ref.ConnectivityState (Value),
        CONSTRAINT FK_ATMStatusHistory_Oper FOREIGN KEY (Operational) REFERENCES ref.OperationalState (Value)
    );
    CREATE INDEX IX_ATMStatusHistory_Atm ON core.ATMStatusHistory (AtmId, ChangedUtc DESC);
    CREATE INDEX IX_ATMStatusHistory_Changed ON core.ATMStatusHistory (ChangedUtc);
END
GO

IF NOT EXISTS (SELECT 1 FROM cfg.Configuration WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine')
    INSERT cfg.Configuration (Scope, ScopeId, ScopeKey, ConfigKey, ConfigValue, ValueType, Description)
    VALUES ('Global', NULL, NULL, 'Status.ProjectionEngine', N'0', 'int',
            N'1 when the status projection engine (ATM360.StatusProjection) owns ATM status. While 1, ingest does not refresh status itself. Keep 0 while the Phase 16 sweep is the writer.');
GO

CREATE OR ALTER VIEW core.vw_ATMStatus
AS
SELECT a.AtmId, a.TerminalId, a.Connectivity, a.Operational, a.StatusReason, a.StatusSinceUtc,
       a.ReportedOperational, a.ReportedReason, a.ReportedUtc,
       a.MaintenanceStartUtc, a.MaintenanceEndUtc,
       CAST(CASE WHEN a.MaintenanceStartUtc <= SYSUTCDATETIME() AND a.MaintenanceEndUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END AS BIT) AS InMaintenance
FROM core.ATM a
WHERE a.IsActive = 1;
GO

/* @Json: [{"a":AtmId,"c":Connectivity,"o":Operational,"r":"reason"}]. Writes only rows that differ, moves StatusSinceUtc only when Connectivity or Operational changes,
   and records each Connectivity or Operational transition. Returns the number of ATMs written in @Changed. */
CREATE OR ALTER PROCEDURE core.usp_ApplyAtmStatusBatch
    @Json    NVARCHAR(MAX),
    @Now     DATETIME2(3) = NULL,
    @Changed INT = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF ISJSON(@Json) <> 1 THROW 50031, 'Json is not valid.', 1;
    DECLARE @n DATETIME2(3) = COALESCE(@Now, SYSUTCDATETIME());
    DECLARE @j TABLE (AtmId INT NOT NULL PRIMARY KEY, C TINYINT NOT NULL, O TINYINT NOT NULL, R NVARCHAR(200) NULL);
    INSERT @j SELECT x.a, x.c, x.o, LEFT(x.r, 200) FROM OPENJSON(@Json) WITH (a INT '$.a', c TINYINT '$.c', o TINYINT '$.o', r NVARCHAR(200) '$.r') x;
    IF EXISTS (SELECT 1 FROM @j j WHERE NOT EXISTS (SELECT 1 FROM ref.ConnectivityState WHERE Value = j.C) OR NOT EXISTS (SELECT 1 FROM ref.OperationalState WHERE Value = j.O))
        THROW 50032, 'A status value is not defined in ref.ConnectivityState or ref.OperationalState.', 1;

    DECLARE @o TABLE (AtmId INT NOT NULL, OldC TINYINT NOT NULL, OldO TINYINT NOT NULL, NewC TINYINT NOT NULL, NewO TINYINT NOT NULL, Reason NVARCHAR(200) NULL);
    BEGIN TRAN;
    UPDATE a
    SET Connectivity = j.C, Operational = j.O, StatusReason = j.R,
        StatusSinceUtc = CASE WHEN a.Connectivity <> j.C OR a.Operational <> j.O THEN @n ELSE a.StatusSinceUtc END
    OUTPUT inserted.AtmId, deleted.Connectivity, deleted.Operational, inserted.Connectivity, inserted.Operational, inserted.StatusReason INTO @o
    FROM core.ATM a
    JOIN @j j ON j.AtmId = a.AtmId
    WHERE a.IsActive = 1 AND (a.Connectivity <> j.C OR a.Operational <> j.O OR COALESCE(a.StatusReason, N'') <> COALESCE(j.R, N''));
    SET @Changed = @@ROWCOUNT;

    INSERT core.ATMStatusHistory (AtmId, ChangedUtc, PreviousConnectivity, Connectivity, PreviousOperational, Operational, Reason)
    SELECT AtmId, @n, OldC, NewC, OldO, NewO, Reason FROM @o WHERE OldC <> NewC OR OldO <> NewO;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE core.usp_PurgeAtmStatusHistory
    @OlderThanUtc DATETIME2(3),
    @Deleted INT = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET @Deleted = 0;
    DECLARE @b INT = 1;
    WHILE @b > 0
    BEGIN
        DELETE TOP (5000) FROM core.ATMStatusHistory WHERE ChangedUtc < @OlderThanUtc;
        SET @b = @@ROWCOUNT;
        SET @Deleted += @b;
    END
END
GO

/* With the engine in charge, an agent's report is picked up on the next cycle instead of being applied here, so two writers never disagree. */
CREATE OR ALTER PROCEDURE core.usp_ApplyAtmReportedState
    @AtmId       INT,
    @State       TINYINT,
    @Reason      NVARCHAR(200),
    @ObservedUtc DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM ref.OperationalState WHERE Value = @State) THROW 50021, 'Unknown operational state.', 1;
    UPDATE core.ATM
    SET ReportedOperational = @State, ReportedReason = LEFT(@Reason, 200), ReportedUtc = @ObservedUtc
    WHERE AtmId = @AtmId AND IsActive = 1 AND (ReportedUtc IS NULL OR ReportedUtc <= @ObservedUtc);
    IF @@ROWCOUNT > 0 AND cfg.fn_GetInt('Status.ProjectionEngine', 0) = 0 EXEC core.usp_RefreshAtmStatus @AtmId = @AtmId;
END
GO

IF DATABASE_PRINCIPAL_ID('atm360_worker') IS NOT NULL
BEGIN
    GRANT EXECUTE ON OBJECT::core.usp_ApplyAtmStatusBatch TO atm360_worker;
    GRANT EXECUTE ON OBJECT::core.usp_PurgeAtmStatusHistory TO atm360_worker;
    GRANT EXECUTE ON OBJECT::cfg.fn_GetInt TO atm360_worker;   -- StatusStore.ReadEngineFlagAsync reads Status.ProjectionEngine directly (found in Phase S5 least-privilege run)
END
IF DATABASE_PRINCIPAL_ID('atm360_api') IS NOT NULL
    GRANT SELECT ON core.ATMStatusHistory TO atm360_api;
GO
PRINT 'Phase 9C applied.';
GO
