/*==============================================================================
 ATM360 | Phase 3 | 08_Seed_Reference_Data.sql
 PRODUCTION seed: vendors and default configuration. Safe to run once on a new
 database. Every value is a documented default; change through cfg.Configuration
 (temporal table keeps the history) and confirm retention values against the
 bank's records-management policy and regulator requirements before go-live.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
INSERT core.ATMVendor (VendorType, Name, ProfileVersion, SupportedXfsVersions) VALUES
 (1, N'Diebold Nixdorf', '1.0.0', '2.00,3.00,3.10,3.20,3.30'),
 (2, N'NCR',             '1.0.0', '2.00,3.00,3.10,3.20,3.30'),
 (3, N'Hyosung',         '1.0.0', '3.00,3.10,3.20,3.30'),
 (4, N'GRG Banking',     '1.0.0', '3.00,3.10,3.20,3.30'),
 (5, N'OKI',             '1.0.0', '3.00,3.10,3.20,3.30'),
 (6, N'Generic XFS',     '1.0.0', '2.00,3.00,3.10,3.20,3.30');
GO
INSERT cfg.Configuration (Scope, ScopeId, ScopeKey, ConfigKey, ConfigValue, ValueType, Description) VALUES
 ('Global',NULL,NULL,'Heartbeat.IntervalSeconds',          N'30',   'int',  N'Agent heartbeat period.'),
 ('Global',NULL,NULL,'Heartbeat.SilentThresholdSeconds',   N'120',  'int',  N'An ATM with no heartbeat for this long is Silent (about 4 missed beats).'),
 ('Global',NULL,NULL,'Heartbeat.SampleMinutes',            N'5',    'int',  N'Interval of sampled heartbeat history rows per ATM.'),
 ('Global',NULL,NULL,'Cash.DefaultLowPercent',             N'15',   'int',  N'Default low-cash threshold (percent of capacity) when none is configured per cassette.'),
 ('Global',NULL,NULL,'Cash.DefaultHighPercent',            N'90',   'int',  N'Default near-full threshold for deposit and recycle units.'),
 ('Global',NULL,NULL,'Ingest.MaxEventAgeDays',             N'30',   'int',  N'Events older than this at ingestion are quarantined (agent outbox bound).'),
 ('Global',NULL,NULL,'Ingest.MaxFutureMinutes',            N'5',    'int',  N'Events dated further in the future than this are quarantined (clock fault).'),
 ('Global',NULL,NULL,'Alert.StaleReplayMinutes',           N'60',   'int',  N'Replayed events older than this may update alerts but never page.'),
 ('Global',NULL,NULL,'Health.AlgorithmVersion',            N'0.1-provisional', 'string', N'Replaced when Phase 12 finalises scoring.'),
 ('Global',NULL,NULL,'Health.HealthyMinScore',             N'80',   'int',  N'Provisional band: Healthy at or above.'),
 ('Global',NULL,NULL,'Health.DegradedMinScore',            N'50',   'int',  N'Provisional band: Degraded at or above; Critical below.'),
 ('Global',NULL,NULL,'Retention.HardwareEvents.HotDays',   N'90',   'int',  N'Events stay in the partitioned rowstore table this long, then move to the columnstore archive.'),
 ('Global',NULL,NULL,'Retention.HardwareEvents.TotalMonths',N'25',  'int',  N'Total event retention (hot + archive), measured from event time.'),
 ('Global',NULL,NULL,'Retention.HeartbeatSample.Days',     N'14',   'int',  N'Sampled heartbeat history.'),
 ('Global',NULL,NULL,'Retention.CashLevelHistory.Months',  N'25',   'int',  N'Cash level history; needs at least two replenishment cycles per season for forecasting.'),
 ('Global',NULL,NULL,'Retention.ATMHealthHistory.Months',  N'13',   'int',  N'Health score history (covers a full year-on-year comparison).'),
 ('Global',NULL,NULL,'Retention.QuarantinedEvents.Days',   N'30',   'int',  N'Rejected-event metadata.'),
 ('Global',NULL,NULL,'Retention.Alerts.OnlineMonths',      N'24',   'int',  N'Resolved/closed alerts stay online this long, then move to the alert archive tables.'),
 ('Global',NULL,NULL,'Retention.AlertsArchive.Years',      N'7',    'int',  N'Alert archive retention.'),
 ('Global',NULL,NULL,'Retention.AuditLog.Years',           N'7',    'int',  N'Audit log retention.'),
 ('Global',NULL,NULL,'Retention.AuditLog.PurgeEnabled',    N'0',    'bool', N'Audit purge is disabled until the export-to-WORM-storage procedure is confirmed.');
GO
EXEC aud.usp_AppendAuditLog @ActorType = 'System', @Actor = N'08_Seed_Reference_Data.sql', @Action = 'SchemaSeeded',
     @EntityType = 'Database', @Details = N'{"script":"08_Seed_Reference_Data","phase":3}';
GO
