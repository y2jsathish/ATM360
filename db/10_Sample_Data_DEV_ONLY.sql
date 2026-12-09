/*==============================================================================
 ATM360 | Phase 3 | 10_Sample_Data_DEV_ONLY.sql
 DEVELOPMENT / TEST ONLY. Ten fictional ATMs (two per vendor) with devices,
 cassettes, statuses, health, heartbeats, events, alerts and history, including
 deliberate faults so every dashboard state has data:

   SAMPLE-NCR-001      printer paper low            -> Degraded, open Warning alert
   SAMPLE-HYOSUNG-002  dispenser hardware error     -> OutOfService, open Critical alert
   SAMPLE-GRG-001      cabinet door open, cassette low
   SAMPLE-OKI-002      recycler cassette empty      -> acknowledged Major alert
   SAMPLE-DN-002       silent (no heartbeat 20 min) -> open Minor alert
   SAMPLE-NCR-002      resolved paper-low alert from a replayed event

 The script refuses to run if any non-sample ATM exists, and refuses to run twice.
 Requires scripts 00-09 to have been executed.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
SET NOCOUNT ON; SET XACT_ABORT ON;
IF EXISTS (SELECT 1 FROM core.ATM WHERE TerminalId NOT LIKE N'SAMPLE-%')
    THROW 50040, N'Refusing to load sample data: real ATMs exist in this database.', 1;
IF EXISTS (SELECT 1 FROM core.ATM WHERE TerminalId LIKE N'SAMPLE-%')
    THROW 50041, N'Sample data is already loaded.', 1;

DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
BEGIN TRANSACTION;

/* ---------------- ATMs ---------------- */
INSERT core.ATM (TerminalId, VendorId, Model, Branch, City, Region, Country, Latitude, Longitude, SiteCriticality,
                 OperatingSystem, XfsVersion, AgentVersion, CellKey, Connectivity, Operational, StatusSinceUtc)
SELECT s.TerminalId, v.VendorId, s.Model, s.Branch, s.City, s.Region, s.Country, s.Lat, s.Lon, s.Crit,
       N'Windows 10 IoT Enterprise LTSC 2021', '3.30', '1.0.0', 0, 1, 1, @now
FROM (VALUES
 (N'SAMPLE-DN-001',      1, N'Sample DN Model A',      N'Sample Branch 01', N'Dubai',      N'Region-A', 'AE', 25.204800, 55.270800, 1),
 (N'SAMPLE-DN-002',      1, N'Sample DN Model B',      N'Sample Branch 02', N'Abu Dhabi',  N'Region-A', 'AE', 24.453900, 54.377300, 0),
 (N'SAMPLE-NCR-001',     2, N'Sample NCR Model A',     N'Sample Branch 03', N'Sharjah',    N'Region-A', 'AE', 25.346300, 55.420900, 0),
 (N'SAMPLE-NCR-002',     2, N'Sample NCR Model B',     N'Sample Branch 04', N'Riyadh',     N'Region-B', 'SA', 24.713600, 46.675300, 1),
 (N'SAMPLE-HYOSUNG-001', 3, N'Sample Hyosung Model A', N'Sample Branch 05', N'Doha',       N'Region-B', 'QA', 25.285400, 51.531000, 0),
 (N'SAMPLE-HYOSUNG-002', 3, N'Sample Hyosung Model B', N'Sample Branch 06', N'Muscat',     N'Region-B', 'OM', 23.588000, 58.382900, 2),
 (N'SAMPLE-GRG-001',     4, N'Sample GRG Model A',     N'Sample Branch 07', N'Manama',     N'Region-C', 'BH', 26.228500, 50.586000, 0),
 (N'SAMPLE-GRG-002',     4, N'Sample GRG Model B',     N'Sample Branch 08', N'Kuwait City',N'Region-C', 'KW', 29.375900, 47.977400, 0),
 (N'SAMPLE-OKI-001',     5, N'Sample OKI Model A',     N'Sample Branch 09', N'Amman',      N'Region-C', 'JO', 31.945400, 35.928400, 0),
 (N'SAMPLE-OKI-002',     5, N'Sample OKI Model B',     N'Sample Branch 10', N'Cairo',      N'Region-C', 'EG', 30.044400, 31.235700, 1)
) s (TerminalId, VendorType, Model, Branch, City, Region, Country, Lat, Lon, Crit)
JOIN core.ATMVendor v ON v.VendorType = s.VendorType AND v.IsActive = 1;

/* ---------------- devices (the "002" ATMs have a recycler instead of a dispenser) ---------------- */
INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName, Manufacturer, Model, FirmwareVersion, CapabilitiesJson)
SELECT a.AtmId,
       CASE WHEN t.Slot = 'CASH' THEN CASE WHEN RIGHT(a.TerminalId, 3) = N'002' THEN 3 ELSE 2 END ELSE t.Class END,
       t.LogicalName, v.Name, t.Model, N'1.0.0', t.Caps
FROM core.ATM a
JOIN core.ATMVendor v ON v.VendorId = a.VendorId
CROSS JOIN (VALUES
 ('IDC',  1, N'IDC30', N'Sample card reader',   N'{"reportsRetainBin":true}'),
 ('CASH', 2, N'CDM30', N'Sample cash module',   N'{"reportsCassetteLevels":true,"reportsCashUnitEvents":true}'),
 ('PTR',  4, N'PTR30', N'Sample receipt printer', N'{"reportsPaperLevel":true}'),
 ('PIN',  5, N'PIN30', N'Sample PIN pad',       N'{}'),
 ('SIU',  6, N'SIU30', N'Sample sensor unit',   N'{"hasTamperSensor":true}')
) t (Slot, Class, LogicalName, Model, Caps)
WHERE a.TerminalId LIKE N'SAMPLE-%';

/* ---------------- current device status: everything healthy first ---------------- */
INSERT core.DeviceStatus (DeviceId, State, Alarm, PaperState, TonerState, TamperActive, AnyDoorOpen, SafeOpen, ObservedUtc, ReceivedUtc)
SELECT d.DeviceId, 1, 1,
       CASE WHEN d.DeviceClass = 4 THEN 1 END, CASE WHEN d.DeviceClass = 4 THEN 1 END,
       CASE WHEN d.DeviceClass = 6 THEN 0 END, CASE WHEN d.DeviceClass = 6 THEN 0 END, CASE WHEN d.DeviceClass = 6 THEN 0 END,
       DATEADD(SECOND, -20, @now), DATEADD(SECOND, -20, @now)
FROM core.ATMDevice d JOIN core.ATM a ON a.AtmId = d.AtmId WHERE a.TerminalId LIKE N'SAMPLE-%';

/* ---------------- cassettes ---------------- */
INSERT core.CashCassette (DeviceId, UnitNumber, CassetteType, CurrencyCode, FaceValue, NoteCount, Capacity,
                          LowThreshold, HighThreshold, CashState, ObservedUtc, LastChangedUtc)
SELECT d.DeviceId, u.Unit, CASE WHEN d.DeviceClass = 3 AND u.Unit >= 3 THEN 2 ELSE 1 END, 'AED', u.Face, u.Cnt, 2000, 300, 1800, 1,
       DATEADD(SECOND, -20, @now), DATEADD(DAY, -2, @now)
FROM core.ATMDevice d
JOIN core.ATM a ON a.AtmId = d.AtmId AND a.TerminalId LIKE N'SAMPLE-%'
CROSS JOIN (VALUES (1, 50, 1500), (2, 100, 1200), (3, 200, 900), (4, 500, 1100)) u (Unit, Face, Cnt)
WHERE d.DeviceClass IN (2, 3);

/* ---------------- deliberate faults ---------------- */
UPDATE s SET PaperState = 2, Alarm = 2, VendorDetail = N'Paper low (sample)'
FROM core.DeviceStatus s JOIN core.ATMDevice d ON d.DeviceId = s.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId
WHERE a.TerminalId = N'SAMPLE-NCR-001' AND d.DeviceClass = 4;

UPDATE s SET State = 5, Alarm = 2, VendorDetail = N'Dispenser transport jam (sample)'
FROM core.DeviceStatus s JOIN core.ATMDevice d ON d.DeviceId = s.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId
WHERE a.TerminalId = N'SAMPLE-HYOSUNG-002' AND d.DeviceClass IN (2, 3);

UPDATE s SET AnyDoorOpen = 1, Alarm = 2, VendorDetail = N'Cabinet door open (sample)',
             DetailJson = N'{"doors":[{"type":"Cabinet","open":true,"locked":false},{"type":"Safe","open":false,"locked":true}]}'
FROM core.DeviceStatus s JOIN core.ATMDevice d ON d.DeviceId = s.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId
WHERE a.TerminalId = N'SAMPLE-GRG-001' AND d.DeviceClass = 6;

UPDATE c SET NoteCount = 250, CashState = 2
FROM core.CashCassette c JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId
WHERE a.TerminalId = N'SAMPLE-GRG-001' AND c.UnitNumber = 1;

UPDATE c SET NoteCount = 0, CashState = 3
FROM core.CashCassette c JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId
WHERE a.TerminalId = N'SAMPLE-OKI-002' AND c.UnitNumber = 2;

UPDATE core.ATM SET Operational = 3, StatusReason = N'Dispenser hardware error', StatusSinceUtc = DATEADD(MINUTE, -45, @now) WHERE TerminalId = N'SAMPLE-HYOSUNG-002';
UPDATE core.ATM SET Operational = 2, StatusReason = N'Receipt printer paper low', StatusSinceUtc = DATEADD(MINUTE, -30, @now)   WHERE TerminalId = N'SAMPLE-NCR-001';
UPDATE core.ATM SET Operational = 2, StatusReason = N'Cabinet door open; cassette 1 low', StatusSinceUtc = DATEADD(MINUTE, -10, @now) WHERE TerminalId = N'SAMPLE-GRG-001';
UPDATE core.ATM SET Operational = 2, StatusReason = N'Cassette 2 empty', StatusSinceUtc = DATEADD(HOUR, -2, @now) WHERE TerminalId = N'SAMPLE-OKI-002';
UPDATE core.ATM SET Connectivity = 2, StatusReason = N'No heartbeat for 20 minutes', StatusSinceUtc = DATEADD(MINUTE, -18, @now) WHERE TerminalId = N'SAMPLE-DN-002';
UPDATE core.ATM SET MaintenanceStartUtc = DATEADD(HOUR, 20, @now), MaintenanceEndUtc = DATEADD(HOUR, 22, @now),
                    MaintenanceReason = N'Planned cash replenishment', MaintenanceReference = N'SAMPLE-VISIT-1001'
WHERE TerminalId = N'SAMPLE-DN-001';

/* ---------------- health ---------------- */
INSERT core.ATMHealth (AtmId, OverallScore, HealthState, DeviceScore, CashScore, NetworkScore, ServiceScore, OsScore, SecurityScore,
                       AlgorithmVersion, CalculatedUtc)
SELECT a.AtmId, h.Overall, h.State, h.Dev, h.Cash, h.Net, 100, 100, h.Sec, N'0.1-provisional', DATEADD(MINUTE, -1, @now)
FROM core.ATM a
JOIN (VALUES
 (N'SAMPLE-DN-001',      97, 1, 100, 100, 100, 100),
 (N'SAMPLE-DN-002',      61, 2, 100, 100,  20, 100),
 (N'SAMPLE-NCR-001',     84, 1,  70, 100, 100, 100),
 (N'SAMPLE-NCR-002',     98, 1, 100, 100, 100, 100),
 (N'SAMPLE-HYOSUNG-001', 96, 1, 100, 100, 100, 100),
 (N'SAMPLE-HYOSUNG-002', 35, 3,   0,  80, 100, 100),
 (N'SAMPLE-GRG-001',     68, 2,  90,  55, 100,  40),
 (N'SAMPLE-GRG-002',     99, 1, 100, 100, 100, 100),
 (N'SAMPLE-OKI-001',     97, 1, 100, 100, 100, 100),
 (N'SAMPLE-OKI-002',     72, 2, 100,  30, 100, 100)
) h (Term, Overall, State, Dev, Cash, Net, Sec) ON h.Term = a.TerminalId;

INSERT core.ATMHealthHistory (CalculatedUtc, AtmId, OverallScore, HealthState, DeviceScore, CashScore, NetworkScore, ServiceScore, OsScore, SecurityScore, AlgorithmVersion)
SELECT DATEADD(HOUR, -x.HoursAgo, h.CalculatedUtc), h.AtmId, CASE WHEN x.HoursAgo = 0 THEN h.OverallScore ELSE 98 END,
       CASE WHEN x.HoursAgo = 0 THEN h.HealthState ELSE 1 END, h.DeviceScore, h.CashScore, h.NetworkScore, h.ServiceScore, h.OsScore, h.SecurityScore, h.AlgorithmVersion
FROM core.ATMHealth h CROSS JOIN (VALUES (0), (6), (12), (24)) x (HoursAgo);

/* ---------------- heartbeat ---------------- */
INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence, SessionId, NodeName, AgentUptimeSeconds, BufferedEventCount, ClockOffsetMs)
SELECT a.AtmId,
       CASE WHEN a.TerminalId = N'SAMPLE-DN-002' THEN DATEADD(MINUTE, -20, @now) ELSE DATEADD(SECOND, -(ABS(CHECKSUM(a.TerminalId)) % 25), @now) END,
       1000, NEWID(), N'ingest-01', 86400, 0, ABS(CHECKSUM(a.TerminalId)) % 400 - 200
FROM core.ATM a WHERE a.TerminalId LIKE N'SAMPLE-%';

/* ---------------- cash history (GRG-001 unit 1 draining) ---------------- */
INSERT core.CashLevelHistory (ObservedUtc, CassetteId, AtmId, NoteCount, Capacity, CashState, Replenished)
SELECT DATEADD(HOUR, -x.HoursAgo, @now), c.CassetteId, d.AtmId, x.Cnt, c.Capacity, x.State, x.Repl
FROM core.CashCassette c JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId
CROSS JOIN (VALUES (48, 2000, 1, 1), (36, 1500, 1, 0), (24, 1000, 1, 0), (12, 600, 1, 0), (0, 250, 2, 0)) x (HoursAgo, Cnt, State, Repl)
WHERE a.TerminalId = N'SAMPLE-GRG-001' AND c.UnitNumber = 1;

/* ---------------- events ---------------- */
INSERT evt.HardwareEvents (OccurredUtc, AtmId, AgentSequence, EventId, DeviceId, VendorType, EventClass, EventType, Severity,
                           DeviceState, DeviceTimeUtc, ReceivedUtc, Replayed, CorrelationKey, Attributes)
SELECT DATEADD(MINUTE, -e.AgeMin, @now), a.AtmId, e.Seq, NEWID(), d.DeviceId, v.VendorType, e.Class, e.EventType, e.Sev, e.DevState,
       DATEADD(MINUTE, -e.AgeMin, @now),
       CASE WHEN e.Replayed = 1 THEN @now ELSE DATEADD(MINUTE, -e.AgeMin, @now) END,
       e.Replayed, e.Corr, e.Attrs
FROM (VALUES
 (N'SAMPLE-NCR-001',     N'PTR30', 101,   30, 4, 'PaperLow',        2, 1, 0, 'NCR-001-PTR-PaperLow',  N'{"paper":"low"}'),
 (N'SAMPLE-HYOSUNG-002', N'CDM30',  55,   45, 2, 'MechanicalFault', 5, 5, 0, 'HY-002-CDM-Jam',        N'{"detail":"transport jam"}'),
 (N'SAMPLE-GRG-001',     N'SIU30',  12,   10, 2, 'DoorOpened',      3, 1, 0, 'GRG-001-SIU-Cabinet',   N'{"door":"Cabinet"}'),
 (N'SAMPLE-GRG-001',     N'CDM30',  11,  180, 4, 'CashLow',         2, 1, 0, 'GRG-001-CDM-Unit1',     N'{"unit":1,"percent":12.5}'),
 (N'SAMPLE-OKI-002',     N'CDM30',  33,  120, 4, 'CashEmpty',       4, 1, 0, 'OKI-002-CDM-Unit2',     N'{"unit":2}'),
 (N'SAMPLE-DN-002',      NULL,      77,   20, 5, 'AgentDisconnected', 3, NULL, 0, 'DN-002-Agent',     N'{"reason":"heartbeat timeout"}'),
 (N'SAMPLE-NCR-002',     N'PTR30',  64,  360, 4, 'PaperLow',        2, 1, 1, 'NCR-002-PTR-PaperLow',  N'{"paper":"low"}'),
 (N'SAMPLE-NCR-002',     N'PTR30',  65,  300, 4, 'PaperOk',         1, 1, 1, 'NCR-002-PTR-PaperLow',  N'{"paper":"ok"}'),
 (N'SAMPLE-DN-001',      N'CDM30',   3, 1440, 2, 'DeviceOnline',    1, 1, 0, NULL,                    NULL),
 (N'SAMPLE-OKI-001',     N'IDC30',   8, 1300, 2, 'DeviceOnline',    1, 1, 0, NULL,                    NULL)
) e (Term, Logical, Seq, AgeMin, Class, EventType, Sev, DevState, Replayed, Corr, Attrs)
JOIN core.ATM a ON a.TerminalId = e.Term
JOIN core.ATMVendor v ON v.VendorId = a.VendorId
LEFT JOIN core.ATMDevice d ON d.AtmId = a.AtmId AND d.LogicalName = e.Logical;

/* ---------------- alerts and history ---------------- */
INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, CorrelationKey, OccurrenceCount, FirstSeenUtc, LastSeenUtc,
                   AcknowledgedUtc, AcknowledgedBy, ResolvedUtc, ResolutionReason, CausedByEventId, CausedByOccurredUtc, Replayed)
SELECT a.AtmId, d.DeviceId, x.AlertType, x.Title, x.Sev, x.State, x.Corr, x.Occ,
       DATEADD(MINUTE, -x.AgeMin, @now), DATEADD(MINUTE, -x.LastAgeMin, @now),
       CASE WHEN x.State = 2 THEN DATEADD(MINUTE, -90, @now) END, CASE WHEN x.State = 2 THEN N'sample.operator' END,
       CASE WHEN x.State = 4 THEN DATEADD(MINUTE, -300, @now) END, CASE WHEN x.State = 4 THEN N'Cleared by device (PaperOk)' END,
       e.EventId, e.OccurredUtc, x.Replayed
FROM (VALUES
 (N'SAMPLE-NCR-001',     N'PTR30', 'PaperLow',        N'Receipt printer paper low',      2, 1, 'NCR-001-PTR-PaperLow', 1,  30,  30, 0, 'PaperLow'),
 (N'SAMPLE-HYOSUNG-002', N'CDM30', 'MechanicalFault', N'Dispenser transport jam',        5, 1, 'HY-002-CDM-Jam',       3,  45,   5, 0, 'MechanicalFault'),
 (N'SAMPLE-OKI-002',     N'CDM30', 'CashEmpty',       N'Cassette 2 empty',               4, 2, 'OKI-002-CDM-Unit2',    1, 120, 120, 0, 'CashEmpty'),
 (N'SAMPLE-DN-002',      NULL,     'AtmSilent',       N'ATM has stopped reporting',      3, 1, 'DN-002-Agent',         1,  18,  18, 0, 'AgentDisconnected'),
 (N'SAMPLE-NCR-002',     N'PTR30', 'PaperLow',        N'Receipt printer paper low',      2, 4, 'NCR-002-PTR-PaperLow', 1, 360, 300, 1, 'PaperLow')
) x (Term, Logical, AlertType, Title, Sev, State, Corr, Occ, AgeMin, LastAgeMin, Replayed, EventType)
JOIN core.ATM a ON a.TerminalId = x.Term
LEFT JOIN core.ATMDevice d ON d.AtmId = a.AtmId AND d.LogicalName = x.Logical
LEFT JOIN evt.HardwareEvents e ON e.AtmId = a.AtmId AND e.EventType = x.EventType AND e.CorrelationKey = x.Corr AND e.Replayed = x.Replayed;

INSERT alr.AlertHistory (AlertId, AtUtc, Action, Actor, FromState, ToState, Notes)
SELECT a.AlertId, a.FirstSeenUtc, 1, N'system:alert-engine', NULL, 1, N'Raised by rule' FROM alr.Alerts a
UNION ALL
SELECT a.AlertId, a.AcknowledgedUtc, 4, a.AcknowledgedBy, 1, 2, N'Operator acknowledged' FROM alr.Alerts a WHERE a.State = 2
UNION ALL
SELECT a.AlertId, a.ResolvedUtc, 9, N'system:alert-engine', 1, 4, a.ResolutionReason FROM alr.Alerts a WHERE a.State = 4
UNION ALL
SELECT a.AlertId, a.LastSeenUtc, 2, N'system:alert-engine', 1, 1, N'Occurrence added' FROM alr.Alerts a WHERE a.OccurrenceCount > 1;

COMMIT TRANSACTION;

EXEC aud.usp_AppendAuditLog @ActorType = 'System', @Actor = N'10_Sample_Data_DEV_ONLY.sql', @Action = 'SampleDataLoaded',
     @EntityType = 'Database', @Details = N'{"atms":10}';
GO
