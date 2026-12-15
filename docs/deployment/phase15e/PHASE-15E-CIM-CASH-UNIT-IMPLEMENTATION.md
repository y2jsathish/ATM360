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

## Not implemented, and exactly why
**CIM cash-unit reader, parser and translator (`ICimCashUnitReader`, `CimCashUnitReader`, `CimCashUnitTranslator`).** Writing them needs three things that exist nowhere in the repository or the uploaded DN captures, and the brief forbids inventing them:
1. the numeric value of the CIM cash-unit information category on DN ProBase (`WFS_INF_CIM_CASH_UNIT_INFO`);
2. the exact native layout the DN service provider returns for it at XFS 3.50 under pack 1 on x86: the cash-unit struct, the nested physical-unit array and the note-number list, with their pointer fields;
3. the CIM banknote-type category and layout, if denominations are to be resolved (the DN tool shows CIM note types such as `263=AED 100`, so DN supports it, but the category is unknown here).

The brief names `WFS_INF_CIM_CASH_UNIT_INFO`, but I did not take the number from memory. The existing `[verify]` rule in `XfsStatusCodes.cs` applies. Where to get them: the DN ProBase XFS SDK headers (`XFSCIM.H`), or an XFS Explorer or Test Tool trace of the DN native cash-unit call with the raw buffer captured in full.

Because of this, **CIM cash-unit inventory, denomination-level CIM counts, capacity, thresholds and CIM reject/retract counters are not available**, and a CashAcceptor status reports `CashUnitsReported = false`. Nothing is estimated.

**CIM event decoders.** No CIM event id is confirmed against a header. DN's CIM service raised 1301, 1302 and 1318 in field captures, but a number seen next to an action is not an identification, and the brief forbids guessing. These events remain canonical "Unknown" events with the raw id, class, service, timestamp and payload preserved, and they now trigger a status refresh.

## Also not done in this increment
- Cash-unit snapshot store beyond the event journal (events carry changes, not periodic snapshots).
- API endpoints `GET /api/v1/atms/{terminalId}/cash-units`, `/cash-units/history`, `/cash-summary`, and dashboard views. The existing server ingests CDM and recycler levels (`POST /cash`, `core.CashLevelHistory`) and shows fleet cash attention; extending it with data-quality and CIM views depends on CIM data that cannot be read yet. `CashUnitChanged` events do reach the server through the existing event ingestion.
- Transport contract changes (the existing DTO is unchanged and still backward compatible).
- Performance measurement (no hardware run).
