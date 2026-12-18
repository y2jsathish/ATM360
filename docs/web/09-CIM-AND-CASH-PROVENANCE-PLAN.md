# CIM publishing and cash-data provenance (G-08): plan

**Status: the server-side provenance part is approved and built in 0.4.0-dev (database script written, NOT applied anywhere). The agent change (real CIM publishing and sending `source`) is a separate workstream that was NOT started: the ATM agent was not modified.**

## What exists
- The API already accepts CIM cash units: `POST /api/v1/ingest/cash-units` (`CashAcceptorSnapshotRequest`) and serves them at `GET /atms/{id}/cash-units`. Unreported values are null, never zero.
- Agent 0.3.x never calls that endpoint, so the portal correctly shows "Not available" for CIM. The portal is already prepared to show real units when they arrive (component test with real values and n/a for unreported fields).
- Replayed **events** carry `Replayed`. Cash snapshots carry nothing equivalent.

## Provenance design (needs approval)
Provenance must come from a trusted field, not from timestamps. Proposal:
1. Add `Source TINYINT NOT NULL DEFAULT 0` to the cash snapshot tables (`core.CashCassette`, `core.CashLevelHistory`, and the CIM unit table): `0 Unknown`, `1 Live`, `2 Replay`, `3 Test`. Existing rows stay `Unknown` because history cannot be proven live after the fact; only new ingests set 1, 2 or 3. Old rows then show "Source not recorded".
2. The ingest request gains an optional `source` that the **agent** sets (`Live` for a hardware read, `Replay` when it re-sends buffered snapshots). The server accepts `Test` only from a certificate in a configured test list, so a lab tool cannot pass as hardware. Missing means Unknown.
3. `cash-units`, `cash-history` and `cash-attention` return `source` (optional property). The portal then labels Live hardware, Historical (stored, timestamped), Replay/Test, and Not available, and never infers any of them from age.

Rollback: `source` is nullable-compatible and ignored by older readers; dropping the column is safe.

## Real CIM publishing in the agent (separate workstream)
1. Read CIM cash-unit info through the existing CEN/XFS integration (`WFS_INF_CIM_CASH_UNIT_INFO` and `WFS_INF_CIM_STATUS`), in the same device-session code that already reads CDM units. No new hardware commands, nothing that moves or counts money.
2. Map to `CashAcceptorUnitDto`; anything the service provider does not return stays null.
3. Publish on the existing snapshot cadence and on `CashUnitChanged` style events, through the existing outbox and mutual-TLS channel, with `source=Live`.
4. Vendor variance: the DN200V lab device is the first target; keep vendor detail in the unit's raw fields rather than normalising away differences.
5. Tests: simulator-based (the repo has an XFS simulator), then the lab DN200V with the CIM actually enumerating units. Acceptance: units appear in the portal with source Live and the correct timestamp.
6. Rollout behind an agent feature flag, default off, so the lab agent can be switched back without a rollback.

## As built (0.4.0-dev, server and portal only)
* `db/34_CashProvenance.sql` (+ `Rollback_34_CashProvenance.sql`): `Source TINYINT NOT NULL DEFAULT 0` (CHECK 0..3) on `core.CashCassette`, `core.CashLevelHistory`, `core.CashAcceptorUnit`; the two ingest procedures get one optional parameter `@Source = 0`. Existing rows become 0 (Unknown). Never run on SQL Server by this project's environment.
* **Backward compatible on purpose.** The ingest endpoints (`/ingest/cash`, `/ingest/cash-units`) accept an optional `source` (`Live`, `Replay`, `Test`). When it is missing, which is every agent today, the API makes exactly the old procedure call, so cash ingest keeps working on a database without the script. With a source on a database without the script the API answers 503 naming the script. The read endpoints fetch the source in a separate query and return `source: null` if the column does not exist, so `cash-attention`, `cash-history` and `cash-units` keep working too.
* `Test` is accepted only from terminals listed in `Api:Ingest:CashTestSourceTerminals` (empty by default). Anything else is 400. A client cannot send `Unknown`; it omits the field.
* **Honest limits.** `Live` is the agent's statement, not something the server can verify. Only data stored after the script is applied and sent by an agent that sets `source` ever shows anything but "Source not recorded".
* Reads: `source` (`Live`, `Replay`, `Test`, `Unknown`, or null when not known to the API) on `cash-units`, `cash-attention` and each `cash-history` point. Portal labels: Live hardware, Replay, Test data, Source not recorded; nothing is shown for null. The labels are never inferred from age.
* Not built: the agent change (CIM publishing, setting `source`); the operator-visible history chart does not yet colour points by source (the field is in the API).

## Agent change (built, off by default, never run on the DN200V)
* `Transport:PublishCashAcceptorUnits` (default **false**) turns on `CashAcceptorSender`, which posts the CIM units the agent already reads for status (`CashAcceptorStatus.Units`) to `POST /api/v1/ingest/cash-units` every `CashReportInterval`. No new XFS call, no command, nothing that moves or counts money. Stale status, units not read in this status, units that failed decoding, duplicate logical numbers, out-of-range values and over-long ids are left out or nulled: nothing is reported as zero because it was unknown, and one bad unit cannot make the server refuse the whole report.
* `Transport:SendCashSource` (default **false**) adds `"source":"Live"` to both the CIM report and the existing dispenser/recycler level report. Turn it on only after `db/34_CashProvenance.sql` is applied: a server without it answers 503 to a report that carries a source, and the agent would retry that report. With both flags off the agent's traffic is the same as 0.3.x.
* The agent never sends `Replay`: cash reports are state, a missed report is replaced by the next one, nothing is queued. It never sends `Test`.
* Mapping: type Deposit to CashIn, Recycle, Retract, Reject, Dispense to Cassette, anything else Unknown; a CIM reports no capacity, so capacity is null and the portal shows n/a; the minimum is sent as the low threshold.
* Tests (executed): 8 new tests in `tests/ATM.Agent.Tests/CashAcceptorTests.cs` (mapping, drop rules, flags default off, interval, sender behaviour, the HTTP request path and body). **Not done:** a run against the XFS simulator or the real DN200V CIM, and the agent MSI/installer package. Whether the DN200V's CIM actually enumerates units is unknown until it is tried with the flag on.
* Rollout: new agent build, then on the ATM set `PublishCashAcceptorUnits=true` first (server at 0.4.0-dev or later, scripts 33 and 34 applied), watch the portal's Cash tab show the units as "Source not recorded", then set `SendCashSource=true` and see "Live hardware". Switch either flag back to false to stop; no rollback of the agent is needed.
