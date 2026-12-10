/*==============================================================================
 ATM360 | Phase 16 | 15_StatusDerivation.sql
 Nothing wrote core.ATM.Connectivity, Operational and StatusSinceUtc, or
 core.DeviceStatus, so every ATM stayed "Unknown" on the dashboard.
 This script adds the write path:

   * Connectivity comes from the heartbeat age (Connected, Silent, Disconnected).
     Silence produces no event, so it is swept on a timer by the worker
     (core.usp_RefreshAtmStatus).
   * The agent already concludes an operational state for the whole ATM and ships
     it as an AtmStateChanged event. The ingest path stores that conclusion with
     core.usp_ApplyAtmReportedState (ReportedOperational, ReportedReason,
     ReportedUtc). The displayed Operational is that conclusion plus a planned
     maintenance window overlay (core.fn_EffectiveOperational), so a window that
     starts or ends changes the display without any event.
   * Device state, alarm and the class specific flags come from device events
     through core.usp_ApplyDeviceStatus.

 Additive; run after 14_Analytics.sql. Re-runnable. Procedures are owned by dbo,
 so the logins need EXECUTE and no table permission.
 Rules: an older observation never overwrites a newer one (Phase 2, 6.1 rule 1);
 connectivity never changes the operational conclusion (rule 3).
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF COL_LENGTH('core.ATM', 'ReportedOperational') IS NULL
    ALTER TABLE core.ATM ADD ReportedOperational TINYINT NULL, ReportedReason NVARCHAR(200) NULL, ReportedUtc DATETIME2(3) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_ATM_ReportedOperational')
    ALTER TABLE core.ATM ADD CONSTRAINT FK_ATM_ReportedOperational FOREIGN KEY (ReportedOperational) REFERENCES ref.OperationalState (Value);
GO

IF NOT EXISTS (SELECT 1 FROM cfg.Configuration WHERE Scope = 'Global' AND ConfigKey = 'Heartbeat.DisconnectedThresholdSeconds')
    INSERT cfg.Configuration (Scope, ScopeId, ScopeKey, ConfigKey, ConfigValue, ValueType, Description)
    VALUES ('Global', NULL, NULL, 'Heartbeat.DisconnectedThresholdSeconds', N'900', 'int',
            N'An ATM with no heartbeat for this long is Disconnected. Between Heartbeat.SilentThresholdSeconds and this value it is Silent.');
GO

/* The displayed operational state. A planned maintenance window shows Maintenance, except that an active tamper (reported reason starts with
   TamperActive) is always shown as it was reported. Otherwise the agent's conclusion, or Unknown before the first one. */
CREATE OR ALTER FUNCTION core.fn_EffectiveOperational
(
    @Reported TINYINT, @ReportedReason NVARCHAR(200), @WindowStart DATETIME2(3), @WindowEnd DATETIME2(3), @Now DATETIME2(3)
)
RETURNS TINYINT
WITH SCHEMABINDING
AS
BEGIN
    RETURN CASE
        WHEN @WindowStart <= @Now AND @WindowEnd > @Now AND COALESCE(@ReportedReason, N'') NOT LIKE N'TamperActive%' THEN CAST(4 AS TINYINT)
        ELSE COALESCE(@Reported, CAST(0 AS TINYINT))
    END;
END
GO

/* Recomputes Connectivity, Operational, StatusReason and StatusSinceUtc for one ATM or all active ATMs, writing only rows that changed.
   StatusSinceUtc moves only when Connectivity or Operational changes. @Now is a test seam. */
CREATE OR ALTER PROCEDURE core.usp_RefreshAtmStatus
    @AtmId   INT = NULL,
    @Now     DATETIME2(3) = NULL,
    @Changed INT = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n DATETIME2(3) = COALESCE(@Now, SYSUTCDATETIME());
    DECLARE @silent BIGINT = cfg.fn_GetInt('Heartbeat.SilentThresholdSeconds', 120);
    DECLARE @disc BIGINT = cfg.fn_GetInt('Heartbeat.DisconnectedThresholdSeconds', 900);
    IF @silent < 1 SET @silent = 120;
    IF @disc <= @silent SET @disc = @silent + 1;

    ;WITH t AS
    (
        SELECT a.AtmId, a.Connectivity AS OldConn, a.Operational AS OldOper, a.StatusReason AS OldReason,
               CAST(CASE WHEN h.LastSeenUtc IS NULL THEN 0
                         WHEN DATEDIFF_BIG(SECOND, h.LastSeenUtc, @n) <= @silent THEN 1
                         WHEN DATEDIFF_BIG(SECOND, h.LastSeenUtc, @n) <= @disc THEN 2
                         ELSE 3 END AS TINYINT) AS NewConn,
               core.fn_EffectiveOperational(a.ReportedOperational, a.ReportedReason, a.MaintenanceStartUtc, a.MaintenanceEndUtc, @n) AS NewOper,
               a.ReportedOperational, a.ReportedReason
        FROM core.ATM a
        LEFT JOIN core.Heartbeat h ON h.AtmId = a.AtmId
        WHERE a.IsActive = 1 AND (@AtmId IS NULL OR a.AtmId = @AtmId)
    ),
    d AS
    (
        SELECT t.*, CASE WHEN t.NewOper = 4 AND COALESCE(t.ReportedOperational, 0) <> 4 THEN N'Maintenance window' ELSE t.ReportedReason END AS NewReason
        FROM t
    )
    UPDATE a
    SET Connectivity = d.NewConn,
        Operational = d.NewOper,
        StatusReason = d.NewReason,
        StatusSinceUtc = CASE WHEN d.NewConn <> d.OldConn OR d.NewOper <> d.OldOper THEN @n ELSE a.StatusSinceUtc END
    FROM core.ATM a
    JOIN d ON d.AtmId = a.AtmId
    WHERE d.NewConn <> d.OldConn OR d.NewOper <> d.OldOper OR COALESCE(d.NewReason, N'') <> COALESCE(d.OldReason, N'');
    SET @Changed = @@ROWCOUNT;
END
GO

/* Stores the agent's operational conclusion when it is not older than the one held, then refreshes that ATM. */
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
    IF @@ROWCOUNT > 0 EXEC core.usp_RefreshAtmStatus @AtmId = @AtmId;
END
GO

/* Upserts the latest snapshot of one device. A null @State keeps the stored state. An observation older than the stored one is ignored. */
CREATE OR ALTER PROCEDURE core.usp_ApplyDeviceStatus
    @DeviceId     INT,
    @State        TINYINT = NULL,
    @Alarm        TINYINT,
    @PaperState   TINYINT = NULL,
    @TamperActive BIT = NULL,
    @AnyDoorOpen  BIT = NULL,
    @SafeOpen     BIT = NULL,
    @DetailJson   NVARCHAR(2000) = NULL,
    @ObservedUtc  DATETIME2(3),
    @ReceivedUtc  DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    IF @DetailJson IS NOT NULL AND ISJSON(@DetailJson) <> 1 THROW 50022, 'DetailJson is not valid JSON.', 1;
    IF @State IS NOT NULL AND NOT EXISTS (SELECT 1 FROM ref.DeviceState WHERE Value = @State) THROW 50023, 'Unknown device state.', 1;
    IF @ObservedUtc > @ReceivedUtc SET @ObservedUtc = @ReceivedUtc;   -- CK_DeviceStatus_Skew

    UPDATE core.DeviceStatus
    SET State = COALESCE(@State, State), Alarm = @Alarm, PaperState = @PaperState, TamperActive = @TamperActive, AnyDoorOpen = @AnyDoorOpen,
        SafeOpen = @SafeOpen, DetailJson = @DetailJson, ObservedUtc = @ObservedUtc, ReceivedUtc = @ReceivedUtc
    WHERE DeviceId = @DeviceId AND ObservedUtc <= @ObservedUtc;
    IF @@ROWCOUNT > 0 RETURN;
    IF EXISTS (SELECT 1 FROM core.DeviceStatus WHERE DeviceId = @DeviceId) RETURN;   -- newer data already stored

    BEGIN TRY
        INSERT core.DeviceStatus (DeviceId, State, Alarm, PaperState, TamperActive, AnyDoorOpen, SafeOpen, DetailJson, ObservedUtc, ReceivedUtc)
        VALUES (@DeviceId, COALESCE(@State, 0), @Alarm, @PaperState, @TamperActive, @AnyDoorOpen, @SafeOpen, @DetailJson, @ObservedUtc, @ReceivedUtc);
    END TRY
    BEGIN CATCH
        IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
        UPDATE core.DeviceStatus   -- another node inserted first
        SET State = COALESCE(@State, State), Alarm = @Alarm, PaperState = @PaperState, TamperActive = @TamperActive, AnyDoorOpen = @AnyDoorOpen,
            SafeOpen = @SafeOpen, DetailJson = @DetailJson, ObservedUtc = @ObservedUtc, ReceivedUtc = @ReceivedUtc
        WHERE DeviceId = @DeviceId AND ObservedUtc <= @ObservedUtc;
    END CATCH;
END
GO

IF DATABASE_PRINCIPAL_ID('atm360_ingest') IS NOT NULL
BEGIN
    GRANT EXECUTE ON OBJECT::core.usp_ApplyAtmReportedState TO atm360_ingest;
    GRANT EXECUTE ON OBJECT::core.usp_ApplyDeviceStatus TO atm360_ingest;
END
IF DATABASE_PRINCIPAL_ID('atm360_worker') IS NOT NULL
    GRANT EXECUTE ON OBJECT::core.usp_RefreshAtmStatus TO atm360_worker;
GO
PRINT 'Phase 16 applied.';
GO
