# Phase 15E: cash reconciliation model

Read-only. Implemented in `ATM.Devices.Abstractions/CashUnits.cs` (`CashReconciler`).

## Inputs and outputs
- Inputs: two lists of `CashUnitObservation` (before and after). Today these come from the existing CDM cash-unit read; CIM units cannot be read yet.
- Output `CashReconciliationReport`: `Deltas` (`ObservedCounterDelta`: device, unit id, currency, face value, before, after, delta, data quality, and `ValueDelta` only when currency and face value are both known), `UnitsNotComparable` (with the reason), `Outcome`, `Caveats`.

## Rules
- A delta is `after - before` on two reported counts. Nothing else.
- A unit is skipped, with a reason, when it is absent on one side, its identity or configuration changed (replacement, reconfiguration), a count was not reported, or the data quality is Unknown or Unsupported.
- `Outcome` is always `NotVerified`. The Agent is monitoring-only and cannot see the host transaction record, so it never states a deposit or withdrawal amount.
- CDM and CIM counters are not netted: their relationship is not established.
- Caveats listed in every report: rejected or retracted notes, recycling, transfers, counter adjustments, replenishment and application accounting can all change a count.
- `CashUnitChanged` events carry the same observed delta and `cause = Undetermined`.

## Status
The reconciler is not yet called by a service or an API: it is a tested library, and the DN200V retest uses it offline on the before and after captures (see the retest plan). There is no automatic before/after transaction capture in the Agent, by design (no transaction data).
