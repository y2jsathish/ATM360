# Phase 15E: implementation status

## Implemented
| Area | Project / file | What |
|---|---|---|
| Canonical model | `ATM.Devices.Abstractions/CashUnits.cs` | `CashUnitObservation` (nullable fields, `CashDataQuality`, stable `CashUnitId`, service class, source), `CashUnitObservations.FromCdm` (from the existing CDM units; missing capacity, face value, currency, threshold stay null) |
| Change detection | same | `CashUnitComparer.Compare`: Inserted, Removed, Replaced, Reconfigured, CountIncreased, CountDecreased, StatusChanged, Low, Empty, Full, Unavailable. Matches by identity, not array position. A count is compared only when both sides reported one with usable quality. Every change carries `ObservedDelta` and `InferredCause = "Undetermined"` |
| Reconciliation | same | `CashReconciler.Reconcile(before, after)`: per-unit `ObservedCounterDelta` (+ value only when currency and face value are both known), a list of units it could not compare and why, `VerifiedTransactionOutcome = NotVerified`, and standard caveats. CDM and CIM counters are never netted |
| Agent events | `ATM.Monitoring.Core` `DeviceChangeKinds.CashUnits`, `DeviceStateCache.CashUnitChanges`; `ATM.EventProcessing.Core` `EventTypes.CashUnitChanged`, `MonitoringEventSource.Map` | one `CashUnitChanged` event per change, with kind, unit id, service class, counts, delta, currency, face value, cause, data quality. No transaction or customer data |
| Journal / offline | existing durable event journal | the events above are journaled and replayed like every other agent event |
| Event to read reconciliation | `DeviceSupervisor.NotificationObserver` | service events already requested an early read (they are critical); user events from a dispenser, recycler or acceptor now do too. One coalesced read-only status read, merged while pending and debounced 500 ms. `WFSExecute` is not used |
| Server reference data | `db/01`, `db/30_CashAcceptor_DeviceClass.sql`, `RefNames`, `AnalyticsEndpoints.ValidateUnits` | device class 8 `CashAcceptor` accepted end to end (see audit item 12) |
| Config / discovery | (Phase 15D) | CIM is `CashAcceptor` |

## Update for 0.5.0
The CIM cash-unit reader, the CIM event decoders and CIM snapshot comparison are now implemented. The blocker described in earlier versions of this page (no category number, no native layout) was removed by reading the official CWA 16926-15:2022 specification and checking the layouts byte for byte against the DN200V Stage A capture. See `PHASE-15E-AGENT-CIM-INTEGRATION.md`.

## Still not done
- Cash-unit snapshot store beyond the event journal (events carry changes, not periodic snapshots).
- API endpoints `GET /api/v1/atms/{terminalId}/cash-units`, `/cash-units/history`, `/cash-summary`, and dashboard views.
- Transport contract changes (the existing DTO is unchanged and still backward compatible).
- Performance measurement (no hardware run).
