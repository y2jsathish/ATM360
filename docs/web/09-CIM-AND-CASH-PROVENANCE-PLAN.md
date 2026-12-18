# CIM publishing and cash-data provenance (G-08): plan

**Status: design only. The provenance part needs a schema change (approval). The agent change is a separate workstream and was not started; the ATM agent was not modified.**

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
