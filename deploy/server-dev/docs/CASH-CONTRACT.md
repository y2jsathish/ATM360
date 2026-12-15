# CIM cash-unit contract (Phase S7)

**Agent 0.3.0 does not publish CIM cash-unit snapshots.** This is the server side only, built backward-compatible and tested with a synthetic replay fixture. Nothing here changes `/ingest/cash` (dispensers and recyclers).

Why a new endpoint: the existing cash path stores units in `core.CashCassette`, which requires a capacity and thresholds, and `core.usp_ReportCashLevels` accepts only device classes 2 and 3. A CIM unit sent to `/ingest/cash` is **counted as skipped and not stored** (test `The_old_cash_endpoint_is_unchanged_and_still_does_not_take_cim_units`).

## Ingest: `POST /api/v1/ingest/cash-units` (agent certificate; terminal = certificate CN)
```json
{ "terminalId": "DN200V-LAB01", "observedUtc": "2026-12-15T12:00:00Z",
  "units": [ { "logicalName": "DN200V-LAB01-CIM", "logicalUnitNumber": 8, "physicalUnitId": "69737", "unitType": "Cassette",
               "currency": "AED", "denomination": 100, "count": 4, "capacity": null, "lowThreshold": null, "cashState": 2 } ] }
```
* `logicalName` must be a registered CashAcceptor (class 8) device of that ATM; an unknown device is **skipped, never created**.
* Everything the agent could not read is `null` and stays `null`: `count`, `capacity`, `lowThreshold`, `currency`, `denomination`, `physicalUnitId`. `cashState` is `ref.CashState` (0 Unknown, 1 Ok, 2 Low, 3 Empty, 4 High, 5 Full, 6 Inoperative, 7 Missing, 8 NotConfigured, 9 Manipulated); use 0 when unknown.
* `unitType`: CashIn, Recycle, Retract, Reject, Cassette, Unknown. Up to 64 units. A duplicate (logicalName, unit number) in one request is refused.
* Idempotent: a replay changes nothing; a snapshot older than the stored one is ignored; history gets one row per change of count or state.
* Response: `{ "accepted": n, "skipped": n, "serverUtc": ... }`.

## Read: `GET /api/v1/atms/{terminalId}/cash-units` (Viewer role, region/vendor scoped)
Returns the stored units with `cashState` as a name and `percentFull` only when both count and capacity were reported.

## Confirmed DN200V fixture (`tests\fixtures\dn200v-cim-confirmed-units.json`)
Logical unit 5: cash-in, 57 notes (Ok). Unit 8: AED 100, 4 notes, Low. Unit 9: AED 500, 4 notes, Low. Unit 10: AED 1000, 0 notes, Empty. **The other six logical units are unverified and are not in the fixture.** No capacity or threshold is invented. The fixture is a synthetic replay built from the XfsExplorer 1.3.1 confirmed-unit list, not a capture of an agent publishing.

## Not done
* Alerts are not raised from CIM snapshots; the alert engine still works from `ConditionRaised` events (class 8 devices are accepted).
* The WPF dashboard does not show CIM units yet (REST endpoint only).
* CIM devices are not in `StatusProjection:CriticalDeviceClasses` (1, 2, 3): a failed CIM degrades the ATM, it does not by itself make it OutOfService. Change that policy deliberately.
