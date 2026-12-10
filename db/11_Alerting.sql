/*==============================================================================
 ATM360 | Phase 11 | 11_Alerting.sql
 Alerting platform: rules, notification channels, escalation steps, the
 notification outbox (which is also the delivery audit), per-alert engine state
 and the engine's read position. Additive: nothing in scripts 01 to 10 changes
 except two new indexes (alr.Alerts, evt.HardwareEvents).
 Run after 07_Security.sql. The alert engine connects as atm360_worker, which
 already holds SELECT, INSERT and UPDATE on the whole alr schema.
 SECRETS ARE NEVER STORED HERE: a channel names its secret (SecretName); the value
 is supplied to the engine by environment or vault.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO

/*============================================================== alr.AlertRules
  An event matches a rule when EventType (and Condition, DeviceClass, VendorType
  when set) match and the event's severity is at least MinEventSeverity.
  Phase 6 reports device problems as ConditionRaised / ConditionCleared events
  carrying the condition name in Attributes, so most rules name a Condition. */
CREATE TABLE alr.AlertRules
(
    RuleId             INT IDENTITY(1,1) NOT NULL,
    Name               NVARCHAR(100)  NOT NULL,
    Enabled            BIT            NOT NULL CONSTRAINT DF_AlertRules_Enabled DEFAULT (1),
    EventType          VARCHAR(64)    NOT NULL,       -- '$SilentAtm' is the engine's own heartbeat-silence trigger
    Condition          VARCHAR(64)    NULL,
    DeviceClass        TINYINT        NULL,
    VendorType         TINYINT        NULL,
    MinEventSeverity   TINYINT        NOT NULL CONSTRAINT DF_AlertRules_MinSev DEFAULT (1),
    AlertType          VARCHAR(64)    NOT NULL,
    Title              NVARCHAR(200)  NOT NULL,
    BaseSeverity       TINYINT        NULL,           -- NULL = use the event's severity
    CriticalityUplift  BIT            NOT NULL CONSTRAINT DF_AlertRules_Uplift DEFAULT (1),   -- High site +1, Critical site +2, capped at Critical
    Scope              VARCHAR(6)     NOT NULL CONSTRAINT DF_AlertRules_Scope DEFAULT ('Device'),   -- one alert per device, or one per ATM
    ClearEventType     VARCHAR(64)    NULL,           -- same Condition and device; resolves after ResolveHoldSeconds without recurrence
    ResolveHoldSeconds INT            NOT NULL CONSTRAINT DF_AlertRules_Hold DEFAULT (60),
    QuietResolveMinutes INT           NULL,           -- also resolve when nothing has recurred for this long
    SuppressesChildren BIT            NOT NULL CONSTRAINT DF_AlertRules_Parent DEFAULT (0),   -- while open, new alerts on the same ATM start Suppressed
    FlapWindowMinutes  INT            NOT NULL CONSTRAINT DF_AlertRules_FlapWin DEFAULT (30),
    FlapThreshold      INT            NOT NULL CONSTRAINT DF_AlertRules_FlapThr DEFAULT (3),  -- reopens inside the window before notifications stop
    NotifyOnRaise      BIT            NOT NULL CONSTRAINT DF_AlertRules_Notify DEFAULT (1),
    Description        NVARCHAR(400)  NULL,
    CONSTRAINT PK_AlertRules PRIMARY KEY CLUSTERED (RuleId),
    CONSTRAINT UQ_AlertRules_Name UNIQUE (Name),
    CONSTRAINT FK_AlertRules_MinSev FOREIGN KEY (MinEventSeverity) REFERENCES ref.SeverityLevel (Value),
    CONSTRAINT FK_AlertRules_BaseSev FOREIGN KEY (BaseSeverity) REFERENCES ref.SeverityLevel (Value),
    CONSTRAINT CK_AlertRules_Scope CHECK (Scope IN ('Device','Atm')),
    CONSTRAINT CK_AlertRules_Hold CHECK (ResolveHoldSeconds BETWEEN 0 AND 86400),
    CONSTRAINT CK_AlertRules_Quiet CHECK (QuietResolveMinutes IS NULL OR QuietResolveMinutes BETWEEN 1 AND 43200),
    CONSTRAINT CK_AlertRules_Flap CHECK (FlapWindowMinutes BETWEEN 0 AND 1440 AND FlapThreshold BETWEEN 1 AND 100)
);
GO

/*====================================================== alr.NotificationChannels */
CREATE TABLE alr.NotificationChannels
(
    ChannelId       INT IDENTITY(1,1) NOT NULL,
    Name            NVARCHAR(100) NOT NULL,
    ChannelType     VARCHAR(10)   NOT NULL,       -- Email | Webhook
    Target          NVARCHAR(400) NOT NULL,       -- address list (Email, separated by ;) or https URL (Webhook). No tokens in URLs.
    SecretName      VARCHAR(100)  NULL,           -- Webhook: name of the signing secret supplied by environment or vault
    MinSeverity     TINYINT       NOT NULL CONSTRAINT DF_Channels_MinSev DEFAULT (4),
    Region          NVARCHAR(100) NULL,           -- NULL = every region
    NotifyOnRaise   BIT           NOT NULL CONSTRAINT DF_Channels_Raise DEFAULT (1),
    NotifyOnResolve BIT           NOT NULL CONSTRAINT DF_Channels_Resolve DEFAULT (1),
    Enabled         BIT           NOT NULL CONSTRAINT DF_Channels_Enabled DEFAULT (1),
    CONSTRAINT PK_NotificationChannels PRIMARY KEY CLUSTERED (ChannelId),
    CONSTRAINT UQ_NotificationChannels_Name UNIQUE (Name),
    CONSTRAINT FK_Channels_MinSev FOREIGN KEY (MinSeverity) REFERENCES ref.SeverityLevel (Value),
    CONSTRAINT CK_Channels_Type CHECK (ChannelType IN ('Email','Webhook')),
    CONSTRAINT CK_Channels_Webhook CHECK (ChannelType <> 'Webhook' OR (Target LIKE 'https://%' AND Target NOT LIKE '%@%' AND Target NOT LIKE '%?%'))
);
GO

/*========================================================= alr.EscalationSteps
  An alert still Open (not acknowledged) AfterMinutes after it was raised, or
  after its previous level, moves to the next Level and notifies that step's
  channel. Several rows may share a Level to reach several channels. */
CREATE TABLE alr.EscalationSteps
(
    StepId        INT IDENTITY(1,1) NOT NULL,
    MinSeverity   TINYINT NOT NULL,
    [Level]       TINYINT NOT NULL,
    AfterMinutes  INT     NOT NULL,
    ChannelId     INT     NOT NULL,
    Enabled       BIT     NOT NULL CONSTRAINT DF_Escalation_Enabled DEFAULT (1),
    CONSTRAINT PK_EscalationSteps PRIMARY KEY CLUSTERED (StepId),
    CONSTRAINT FK_Escalation_Sev FOREIGN KEY (MinSeverity) REFERENCES ref.SeverityLevel (Value),
    CONSTRAINT FK_Escalation_Channel FOREIGN KEY (ChannelId) REFERENCES alr.NotificationChannels (ChannelId),
    CONSTRAINT CK_Escalation_Level CHECK ([Level] BETWEEN 1 AND 9),
    CONSTRAINT CK_Escalation_After CHECK (AfterMinutes BETWEEN 1 AND 10080)
);
GO

/*======================================================== alr.NotificationOutbox
  One row per notification per channel. Written in the same transaction that
  changes the alert, so a notification exists exactly when the change committed.
  DedupKey makes the write idempotent. The rows are kept: they are the delivery audit. */
CREATE TABLE alr.NotificationOutbox
(
    NotificationId BIGINT IDENTITY(1,1) NOT NULL,
    DedupKey       VARCHAR(80)   NOT NULL,
    AlertId        BIGINT        NOT NULL,
    ChannelId      INT           NOT NULL,
    Kind           VARCHAR(10)   NOT NULL,        -- Raised | Escalated | Released | Resolved
    [Level]        TINYINT       NOT NULL CONSTRAINT DF_Outbox_Level DEFAULT (0),
    Payload        NVARCHAR(2000) NOT NULL,
    Status         TINYINT       NOT NULL CONSTRAINT DF_Outbox_Status DEFAULT (1),   -- 1 Pending, 2 Sent, 3 Dead
    Attempts       INT           NOT NULL CONSTRAINT DF_Outbox_Attempts DEFAULT (0),
    NextAttemptUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_Outbox_Next DEFAULT (SYSUTCDATETIME()),
    LeaseUntilUtc  DATETIME2(3)  NULL,
    LastError      NVARCHAR(400) NULL,
    CreatedUtc     DATETIME2(3)  NOT NULL CONSTRAINT DF_Outbox_Created DEFAULT (SYSUTCDATETIME()),
    SentUtc        DATETIME2(3)  NULL,
    CONSTRAINT PK_NotificationOutbox PRIMARY KEY CLUSTERED (NotificationId),
    CONSTRAINT UQ_NotificationOutbox_Dedup UNIQUE (DedupKey),
    CONSTRAINT FK_Outbox_Alert FOREIGN KEY (AlertId) REFERENCES alr.Alerts (AlertId),
    CONSTRAINT FK_Outbox_Channel FOREIGN KEY (ChannelId) REFERENCES alr.NotificationChannels (ChannelId),
    CONSTRAINT CK_Outbox_Kind CHECK (Kind IN ('Raised','Escalated','Released','Resolved')),
    CONSTRAINT CK_Outbox_Status CHECK (Status IN (1,2,3)),
    CONSTRAINT CK_Outbox_Json CHECK (ISJSON(Payload) = 1)
);
CREATE NONCLUSTERED INDEX IX_Outbox_Due ON alr.NotificationOutbox (NextAttemptUtc) INCLUDE (ChannelId, LeaseUntilUtc) WHERE Status = 1;
CREATE NONCLUSTERED INDEX IX_Outbox_Alert ON alr.NotificationOutbox (AlertId, Kind) INCLUDE (ChannelId, Status);
GO

/*========================================================= alr.AlertEngineState
  What the engine knows about an alert beyond the Phase 3 columns. Operators never
  write here, so manual changes to alr.Alerts cannot corrupt it. */
CREATE TABLE alr.AlertEngineState
(
    AlertId             BIGINT       NOT NULL,
    RuleId              INT          NOT NULL,
    ParentAlertId       BIGINT       NULL,
    SuppressReason      VARCHAR(12)  NULL,         -- Parent | Maintenance; NULL = not suppressed by the engine
    ClearReportedUtc    DATETIME2(3) NULL,
    EscalationLevel     TINYINT      NOT NULL CONSTRAINT DF_EngState_Level DEFAULT (0),
    NextEscalationUtc   DATETIME2(3) NULL,
    ReopenCount         INT          NOT NULL CONSTRAINT DF_EngState_Reopen DEFAULT (0),
    FlapWindowStartUtc  DATETIME2(3) NULL,
    CONSTRAINT PK_AlertEngineState PRIMARY KEY CLUSTERED (AlertId),
    CONSTRAINT FK_EngState_Alert FOREIGN KEY (AlertId) REFERENCES alr.Alerts (AlertId),
    CONSTRAINT CK_EngState_Reason CHECK (SuppressReason IS NULL OR SuppressReason IN ('Parent','Maintenance'))
);
CREATE NONCLUSTERED INDEX IX_EngState_Escalation ON alr.AlertEngineState (NextEscalationUtc) WHERE NextEscalationUtc IS NOT NULL;
CREATE NONCLUSTERED INDEX IX_EngState_Parent ON alr.AlertEngineState (ParentAlertId) WHERE ParentAlertId IS NOT NULL;
GO

/*======================================================= alr.EngineCheckpoint
  The engine's read position in evt.HardwareEvents: (ReceivedUtc, EventId) of the
  last event it finished with. Advanced in the same transaction as that event's effects. */
CREATE TABLE alr.EngineCheckpoint
(
    Name        VARCHAR(40)      NOT NULL CONSTRAINT PK_EngineCheckpoint PRIMARY KEY,
    ReceivedUtc DATETIME2(3)     NOT NULL,
    EventId     UNIQUEIDENTIFIER NOT NULL
);
INSERT alr.EngineCheckpoint (Name, ReceivedUtc, EventId) VALUES ('AlertEngine', SYSUTCDATETIME(), '00000000-0000-0000-0000-000000000000');
GO

/*============================================================== indexes on existing tables */
-- One active alert per correlation key: protects against two engines (or a bug) raising the same alert twice.
-- Phase 3 already allows one live alert per (AtmId, DeviceId, AlertType) (UQ_Alerts_OpenDedupe), so two rules must not share an AlertType.
CREATE UNIQUE NONCLUSTERED INDEX UX_Alerts_ActiveKey ON alr.Alerts (CorrelationKey)
    WHERE CorrelationKey IS NOT NULL AND State IN (1, 2, 3);
-- The engine reads new events by arrival time. The table is partitioned by OccurredUtc, so each read probes every partition.
CREATE NONCLUSTERED INDEX IX_HwEvents_Received ON evt.HardwareEvents (ReceivedUtc, EventId)
    INCLUDE (DeviceId, VendorType, EventClass, EventType, Severity, DeviceState, Replayed, Attributes);
GO

/*================================================================ permissions
  The API does not need to see where notifications go, and a webhook URL is sensitive. */
DENY SELECT ON alr.NotificationChannels TO atm360_api;
DENY SELECT ON alr.NotificationOutbox   TO atm360_api;
DENY SELECT ON alr.EscalationSteps      TO atm360_api;
GO

/*================================================================ default rules
  Starting point, not policy: severities come from the Phase 6 findings, uplifted for critical sites.
  Disable, change or add rows to suit the bank. */
INSERT alr.AlertRules (Name, EventType, Condition, AlertType, Title, BaseSeverity, Scope, ClearEventType, SuppressesChildren, Description)
VALUES
 (N'ATM silent',            '$SilentAtm',      NULL,            'AtmOffline',     N'ATM has stopped reporting',        5, 'Atm',    NULL,               1, N'No heartbeat inside Heartbeat.SilentThresholdSeconds. Parent of every other alert on the ATM while it lasts.'),
 (N'Device unreachable',    'ConditionRaised', 'Unreachable',   'DeviceUnreachable', N'Device not reachable',           NULL, 'Device', 'ConditionCleared', 1, N'Link to the device is down or its status is stale.');
INSERT alr.AlertRules (Name, EventType, Condition, AlertType, Title, BaseSeverity, Scope, ClearEventType)
VALUES
 (N'Cash empty',            'ConditionRaised', 'CashEmpty',     'CashEmpty',      N'Cash dispenser has no cash',       NULL, 'Device', 'ConditionCleared'),
 (N'Cash low',              'ConditionRaised', 'CashLow',       'CashLow',        N'Cash is running low',              NULL, 'Device', 'ConditionCleared'),
 (N'Paper out',             'ConditionRaised', 'PaperOut',      'PaperOut',       N'Receipt printer is out of paper',  NULL, 'Device', 'ConditionCleared'),
 (N'Paper low',             'ConditionRaised', 'PaperLow',      'PaperLow',       N'Receipt printer paper is low',     NULL, 'Device', 'ConditionCleared'),
 (N'Hardware error',        'ConditionRaised', 'HardwareError', 'HardwareError',  N'Hardware error',                   NULL, 'Device', 'ConditionCleared'),
 (N'Mechanical error',      'ConditionRaised', 'MechanicalError','MechanicalError', N'Mechanical error',               NULL, 'Device', 'ConditionCleared'),
 (N'Out of service',        'ConditionRaised', 'OutOfService',  'DeviceOutOfService', N'Device out of service',         NULL, 'Device', 'ConditionCleared'),
 (N'Tamper',                'ConditionRaised', 'Tamper',        'Tamper',         N'Tamper detected',                  5,    'Device', 'ConditionCleared'),
 (N'Safe door open',        'ConditionRaised', 'SafeOpen',      'SafeOpen',       N'Safe door open',                   NULL, 'Device', 'ConditionCleared'),
 (N'Door open',             'ConditionRaised', 'DoorOpen',      'DoorOpen',       N'Door open',                        NULL, 'Device', 'ConditionCleared'),
 (N'Fraud suspected',       'ConditionRaised', 'FraudSuspected','FraudSuspected', N'Fraud suspected',                  5,    'Device', 'ConditionCleared');
GO
