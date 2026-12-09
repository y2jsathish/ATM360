/*==============================================================================
 ATM360 | Phase 3 | 05_Indexes.sql
 Secondary indexes, each tied to a named workload query (see design doc 4.2).
 Indexes on partitioned tables are partition-ALIGNED (they inherit ps_MonthlyUtc).
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
/* core.ATM : fleet filters by vendor / region / operational state */
CREATE NONCLUSTERED INDEX IX_ATM_Vendor   ON core.ATM (VendorId) INCLUDE (Operational, Connectivity, Region) WHERE IsActive = 1;
CREATE NONCLUSTERED INDEX IX_ATM_Region   ON core.ATM (Region, Operational) INCLUDE (VendorId, Connectivity, SiteCriticality) WHERE IsActive = 1;
CREATE NONCLUSTERED INDEX IX_ATM_Status   ON core.ATM (Operational, Connectivity) INCLUDE (StatusSinceUtc) WHERE IsActive = 1;
GO
/* core.ATMDevice : list devices of an ATM */
CREATE NONCLUSTERED INDEX IX_ATMDevice_Atm ON core.ATMDevice (AtmId) INCLUDE (DeviceClass, LogicalName, IsActive);
GO
/* core.DeviceStatus : "show me every faulted device / open door / tamper / paper problem" (tiny filtered indexes;
   filtered predicates cannot use OR, hence one index per flag) */
CREATE NONCLUSTERED INDEX IX_DeviceStatus_Faulted ON core.DeviceStatus (State) INCLUDE (Alarm, ObservedUtc) WHERE State >= 2 AND State <> 7;
CREATE NONCLUSTERED INDEX IX_DeviceStatus_Tamper   ON core.DeviceStatus (DeviceId) INCLUDE (ObservedUtc) WHERE TamperActive = 1;
CREATE NONCLUSTERED INDEX IX_DeviceStatus_DoorOpen ON core.DeviceStatus (DeviceId) INCLUDE (ObservedUtc) WHERE AnyDoorOpen = 1;
CREATE NONCLUSTERED INDEX IX_DeviceStatus_SafeOpen ON core.DeviceStatus (DeviceId) INCLUDE (ObservedUtc) WHERE SafeOpen = 1;
CREATE NONCLUSTERED INDEX IX_DeviceStatus_Paper   ON core.DeviceStatus (PaperState) INCLUDE (ObservedUtc) WHERE PaperState >= 2 AND PaperState <= 4;
GO
/* core.CashCassette : cash screen - units needing attention */
CREATE NONCLUSTERED INDEX IX_CashCassette_Attention ON core.CashCassette (CashState) INCLUDE (DeviceId, NoteCount, Capacity, PercentFull) WHERE CashState >= 2 AND CashState <> 8;
GO
/* core.ATMHealth : lowest-scoring ATMs first */
CREATE NONCLUSTERED INDEX IX_ATMHealth_Score ON core.ATMHealth (HealthState, OverallScore) INCLUDE (CalculatedUtc);
GO
/* core.Heartbeat : silent-ATM sweep (range scan on oldest LastSeenUtc) */
CREATE NONCLUSTERED INDEX IX_Heartbeat_LastSeen ON core.Heartbeat (LastSeenUtc) INCLUDE (SessionId, NodeName);
GO
/* time-series history by entity */
CREATE NONCLUSTERED INDEX IX_HeartbeatSample_Atm  ON core.HeartbeatSample  (AtmId, SampledUtc DESC);
CREATE NONCLUSTERED INDEX IX_CashLevelHistory_Atm ON core.CashLevelHistory (CassetteId, ObservedUtc DESC) INCLUDE (NoteCount, CashState, Replenished);
CREATE NONCLUSTERED INDEX IX_ATMHealthHistory_Atm ON core.ATMHealthHistory (AtmId, CalculatedUtc DESC) INCLUDE (OverallScore, HealthState);
GO
/* evt.HardwareEvents */
CREATE NONCLUSTERED INDEX IX_HwEvents_Atm      ON evt.HardwareEvents (AtmId, OccurredUtc DESC) INCLUDE (EventType, Severity, DeviceId, EventClass);
CREATE NONCLUSTERED INDEX IX_HwEvents_Severe   ON evt.HardwareEvents (OccurredUtc DESC, AtmId) INCLUDE (EventType, Severity, DeviceId) WHERE Severity >= 4;
CREATE NONCLUSTERED INDEX IX_HwEvents_Vendor   ON evt.HardwareEvents (VendorType, EventType, OccurredUtc DESC) INCLUDE (AtmId);
CREATE NONCLUSTERED INDEX IX_HwEvents_EventId  ON evt.HardwareEvents (EventId);
CREATE NONCLUSTERED INDEX IX_HwEvents_Corr     ON evt.HardwareEvents (CorrelationKey, OccurredUtc) INCLUDE (AtmId, EventType) WHERE CorrelationKey IS NOT NULL;
GO
/* alr.Alerts */
CREATE UNIQUE NONCLUSTERED INDEX UQ_Alerts_OpenDedupe ON alr.Alerts (AtmId, DeviceId, AlertType) WHERE State <= 3;   -- one live alert per key (NULL DeviceId compares equal)
CREATE NONCLUSTERED INDEX IX_Alerts_Live       ON alr.Alerts (State, Severity DESC, LastSeenUtc DESC) INCLUDE (AtmId, DeviceId, AlertType, Title, OccurrenceCount) WHERE State <= 3;
CREATE NONCLUSTERED INDEX IX_Alerts_Atm        ON alr.Alerts (AtmId, FirstSeenUtc DESC) INCLUDE (AlertType, Severity, State);
CREATE NONCLUSTERED INDEX IX_Alerts_Correlation ON alr.Alerts (CorrelationKey) INCLUDE (AtmId, State) WHERE CorrelationKey IS NOT NULL;
CREATE NONCLUSTERED INDEX IX_Alerts_ResolvedAge ON alr.Alerts (ResolvedUtc) WHERE State >= 4;
GO
/* aud.AuditLog */
CREATE NONCLUSTERED INDEX IX_Audit_Actor  ON aud.AuditLog (Actor, OccurredUtc DESC) INCLUDE (Action, EntityType, EntityId);
CREATE NONCLUSTERED INDEX IX_Audit_Entity ON aud.AuditLog (EntityType, EntityId, OccurredUtc DESC) INCLUDE (Action, Actor);
GO
