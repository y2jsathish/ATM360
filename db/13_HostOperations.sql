/*==============================================================================
 ATM360 | Phase 13 | 13_HostOperations.sql
 Advanced operations: the latest report about the computer inside each ATM
 (CPU, memory, disks, services, XFS manager, BIOS, firmware, Intel AMT) and the
 default alert rules for the conditions the agent raises about it.
 Additive; run after 11_Alerting.sql. Re-runnable.
 The agent connects to the API, which writes through core.usp_UpsertHostTelemetry
 (EXECUTE is granted to atm360_ingest; the procedure is owned by dbo, so the
 ingest login needs no table permission). Readers use atm360_api SELECT on core.
 No secrets: the snapshot holds versions and counters, never credentials.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

IF OBJECT_ID('core.HostTelemetry') IS NULL
CREATE TABLE core.HostTelemetry
(
    AtmId              INT            NOT NULL,
    CapturedUtc        DATETIME2(3)   NOT NULL,   -- the agent's clock
    ReceivedUtc        DATETIME2(3)   NOT NULL,   -- the server's clock
    CpuPercent         TINYINT        NULL,
    MemoryAvailPercent TINYINT        NULL,
    MinDiskFreePercent TINYINT        NULL,       -- worst fixed disk
    NetworkAdaptersUp  SMALLINT       NULL,
    PendingReboot      BIT            NULL,
    BiosVendor         NVARCHAR(100)  NULL,
    BiosVersion        NVARCHAR(100)  NULL,
    XfsManagerVersion  NVARCHAR(50)   NULL,
    AmtVersion         NVARCHAR(50)   NULL,
    AmtProvisioning    VARCHAR(20)    NULL,
    OsName             NVARCHAR(100)  NULL,
    SnapshotJson       NVARCHAR(MAX)  NOT NULL,
    CONSTRAINT PK_HostTelemetry PRIMARY KEY CLUSTERED (AtmId),
    CONSTRAINT FK_HostTelemetry_ATM FOREIGN KEY (AtmId) REFERENCES core.ATM (AtmId),
    CONSTRAINT CK_HostTelemetry_Json CHECK (ISJSON(SnapshotJson) = 1),
    CONSTRAINT CK_HostTelemetry_Percent CHECK ((CpuPercent IS NULL OR CpuPercent <= 100) AND (MemoryAvailPercent IS NULL OR MemoryAvailPercent <= 100) AND (MinDiskFreePercent IS NULL OR MinDiskFreePercent <= 100))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HostTelemetry_Bios' AND object_id = OBJECT_ID('core.HostTelemetry'))
    CREATE NONCLUSTERED INDEX IX_HostTelemetry_Bios ON core.HostTelemetry (BiosVendor, BiosVersion) INCLUDE (AmtVersion, XfsManagerVersion, OsName);
GO

/* Latest report wins. An older snapshot (a retry that arrives late) is ignored, so an outage replay cannot overwrite newer data.
   Also keeps core.ATM.OperatingSystem current, which Phase 12's OS score reads. */
CREATE OR ALTER PROCEDURE core.usp_UpsertHostTelemetry
    @AtmId              INT,
    @CapturedUtc        DATETIME2(3),
    @CpuPercent         TINYINT = NULL,
    @MemoryAvailPercent TINYINT = NULL,
    @MinDiskFreePercent TINYINT = NULL,
    @NetworkAdaptersUp  SMALLINT = NULL,
    @PendingReboot      BIT = NULL,
    @BiosVendor         NVARCHAR(100) = NULL,
    @BiosVersion        NVARCHAR(100) = NULL,
    @XfsManagerVersion  NVARCHAR(50) = NULL,
    @AmtVersion         NVARCHAR(50) = NULL,
    @AmtProvisioning    VARCHAR(20) = NULL,
    @OsName             NVARCHAR(100) = NULL,
    @SnapshotJson       NVARCHAR(MAX),
    @Stored             BIT = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
    SET @Stored = 0;

    UPDATE core.HostTelemetry
       SET CapturedUtc = @CapturedUtc, ReceivedUtc = @now, CpuPercent = @CpuPercent, MemoryAvailPercent = @MemoryAvailPercent,
           MinDiskFreePercent = @MinDiskFreePercent, NetworkAdaptersUp = @NetworkAdaptersUp, PendingReboot = @PendingReboot,
           BiosVendor = @BiosVendor, BiosVersion = @BiosVersion, XfsManagerVersion = @XfsManagerVersion, AmtVersion = @AmtVersion,
           AmtProvisioning = @AmtProvisioning, OsName = @OsName, SnapshotJson = @SnapshotJson
     WHERE AtmId = @AtmId AND CapturedUtc < @CapturedUtc;
    IF @@ROWCOUNT = 1
        SET @Stored = 1;
    ELSE IF NOT EXISTS (SELECT 1 FROM core.HostTelemetry WHERE AtmId = @AtmId)
    BEGIN
        BEGIN TRY
            INSERT core.HostTelemetry (AtmId, CapturedUtc, ReceivedUtc, CpuPercent, MemoryAvailPercent, MinDiskFreePercent, NetworkAdaptersUp, PendingReboot,
                                       BiosVendor, BiosVersion, XfsManagerVersion, AmtVersion, AmtProvisioning, OsName, SnapshotJson)
            VALUES (@AtmId, @CapturedUtc, @now, @CpuPercent, @MemoryAvailPercent, @MinDiskFreePercent, @NetworkAdaptersUp, @PendingReboot,
                    @BiosVendor, @BiosVersion, @XfsManagerVersion, @AmtVersion, @AmtProvisioning, @OsName, @SnapshotJson);
            SET @Stored = 1;
        END TRY
        BEGIN CATCH
            IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;   -- two nodes inserted the first row at once: the other one won
        END CATCH
    END

    IF @Stored = 1 AND @OsName IS NOT NULL
        UPDATE core.ATM SET OperatingSystem = @OsName, ModifiedUtc = SYSUTCDATETIME() WHERE AtmId = @AtmId AND ISNULL(OperatingSystem, N'') <> @OsName;
END;
GO
IF DATABASE_PRINCIPAL_ID('atm360_ingest') IS NOT NULL GRANT EXECUTE ON core.usp_UpsertHostTelemetry TO atm360_ingest;
IF DATABASE_PRINCIPAL_ID('atm360_worker') IS NOT NULL GRANT SELECT ON core.HostTelemetry TO atm360_worker;
IF DATABASE_PRINCIPAL_ID('atm360_api') IS NOT NULL GRANT SELECT ON core.HostTelemetry TO atm360_api;
GO

/*============================================================== default alert rules
  The agent raises these as ConditionRaised / ConditionCleared events (Attributes.condition) with no device, so each rule is ATM-scoped.
  Severities are the starting point; change or disable rows to suit the bank. Re-runnable: a rule is added only if its AlertType is missing. */
;WITH r (Name, Condition, AlertType, Title, BaseSeverity, ResolveHold, Description) AS
(
    SELECT * FROM (VALUES
     (N'CPU high',                 'CpuHigh',               'CpuHigh',               N'CPU is saturated',                       2, 120, N'CPU above the agent threshold for the configured time.'),
     (N'Memory low',               'MemoryLow',             'MemoryLow',             N'Available memory is low',                2, 120, N'Available memory below the agent threshold.'),
     (N'Disk space low',           'DiskLow',               'DiskLow',               N'A disk is running out of space',         3, 300, N'A fixed disk is below the warning free-space threshold.'),
     (N'Disk space critical',      'DiskCritical',          'DiskCritical',          N'A disk is almost full',                  4, 300, N'A fixed disk is below the critical free-space threshold. Journals and logs may stop.'),
     (N'Windows service stopped',  'ServiceStopped',        'ServiceStopped',        N'A monitored Windows service is not running', 4, 60, N'One or more services named in the agent configuration are not running.'),
     (N'Application down',         'ApplicationDown',       'ApplicationDown',       N'A monitored application is not running', 4, 60, N'One or more applications named in the agent configuration have no process.'),
     (N'XFS manager missing',      'XfsManagerMissing',     'XfsManagerMissing',     N'The XFS manager is not installed',       4, 300, N'msxfs.dll or the XFS registry root was not found. Device monitoring cannot work.'),
     (N'Network down',             'NetworkDown',           'NetworkDown',           N'No network adapter is up',               4, 60, N'Every network adapter is down.'),
     (N'Reboot pending',           'PendingReboot',         'PendingReboot',         N'A restart has been pending for too long', 2, 600, N'Windows has needed a restart for longer than the agent threshold.'),
     (N'Firmware below baseline',  'FirmwareBelowBaseline', 'FirmwareBelowBaseline', N'Firmware or BIOS is older than the baseline', 3, 600, N'A component version is lower than the minimum set in the agent configuration.'),
     (N'Remote management down',   'RemoteManagementDown',  'RemoteManagementDown',  N'Remote management is not available',     3, 300, N'Intel AMT or its management service is not healthy, and the configuration requires it.')
    ) v (a, b, c, d, e, f, g)
)
INSERT alr.AlertRules (Name, EventType, Condition, AlertType, Title, BaseSeverity, Scope, ClearEventType, ResolveHoldSeconds, Description)
SELECT r.Name, 'ConditionRaised', r.Condition, r.AlertType, r.Title, r.BaseSeverity, 'Atm', 'ConditionCleared', r.ResolveHold, r.Description
FROM r
WHERE NOT EXISTS (SELECT 1 FROM alr.AlertRules x WHERE x.AlertType = r.AlertType);
GO
