# Phase 18J and 18M: compliance management and vendor management

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: `FleetManagement:Compliance:Enabled` (with `FleetManagement:Enabled`). Project: `ATM360.Compliance`. Script: `db/27_Compliance_Vendors.sql`.

## What it is

- **Compliance (18J):** a fixed set of controls checked against the fleet records the platform already holds (assets, inventory, firmware catalogue, baselines, certificates, vendor dates). The result is a score, a list of findings per asset, and a saved snapshot per bank so a trend can be shown.
- **Exceptions (18J):** a time-limited waiver of one control for one asset. Someone other than the requester approves it. It removes the failure from the score until it expires or is revoked. The finding stays visible on the asset as "waived".
- **Vendor management (18M):** contact and escalation details for each of the five vendors (and generic XFS), the dates when a model stops being sold and supported, and support contracts per bank.

## What it is not

- It **does not read from or send anything to a terminal.** Compliance is computed from fleet records. The project references only the other fleet projects, not the agent, the gateway or Remote Operations (tested).
- A control that needs a module that is switched off (for example certificates) is reported as **not assessed**, not as passed. A score never counts what could not be checked.
- Vendor profiles are business contacts. Do not put logins or keys in the free-text fields. No financial or secret wording in the model or script (tested).

## Controls

| Id | Checks | Severity |
|---|---|---|
| ASSET-001 | An Active asset is linked to a terminal id so it can be monitored | Major |
| ASSET-002 | Warranty has not ended and does not end within `WarrantyWarningDays` | Warning |
| ASSET-003 | A leased asset's lease is current (leased assets only) | Warning |
| INV-001 | Hardware or software was reported within `InventoryStaleDays` | Major |
| FW-001 | No part runs a revoked firmware release | Critical |
| FW-002 | No part is behind the newest approved firmware | Warning |
| CFG-001 | Versions match every approved baseline that covers the asset | by rule severity |
| CERT-001 | Certificates are not expired, expiring, weak or revoked | Critical when expired or revoked, otherwise Major |
| VEND-001 | The model has not passed the vendor's end-of-support date | Major |

Only operational assets are judged on most controls. Ended and decommissioned assets are not judged. The score is passed checks divided by passed plus failed checks, as a percentage, per fleet and per bank. Waived checks count as neither.

## Exceptions

```mermaid
stateDiagram-v2
  [*] --> Pending: request (reason, expiry)
  Pending --> Approved: a different person
  Pending --> Rejected: a different person, with a note
  Pending --> Revoked: reason
  Approved --> Revoked: reason
```

An exception must end in the future and within `MaxExceptionDays`. An asset can have one pending or approved exception per control (a closed one does not block a new request). The approver comes from the token and is refused if it is the requester. The script repeats the rule.

## Vendor dates

A model entry matches the asset's model text with `*` as the only wildcard, for one vendor. The entry with the longest non-wildcard text wins, so `SelfServ 84` beats `SelfServ*`. End of support in the past gives EndOfSupport, end of sale in the past gives EndOfSale, a match with neither is Supported, no match is Unknown. Profiles and model dates are shared by every bank, so changing them needs an all-bank scope. Contracts belong to a bank and follow bank scope.

## Endpoints (under `/api/v1/fleet`)

| Path | Role | Purpose |
|---|---|---|
| GET `/compliance/controls` | Viewer | The control list |
| GET `/compliance/report` | Supervisor | Score, per-control counts, findings (`bank`, `region`, `vendor`, `take`) |
| GET `/compliance/assets/{id}` | Viewer | One asset's findings and waived findings |
| GET `/compliance/snapshots` | Supervisor | Saved results |
| POST `/compliance/snapshots` | Administrator | Save one snapshot per bank now |
| GET `/compliance/exceptions`, `/{id}` | Viewer | Read |
| POST `/compliance/exceptions`, `/{id}/decide`, `/{id}/revoke` | Administrator | Request, decide, revoke |
| GET `/vendors`, `/vendors/models`, `/vendors/contracts` | Viewer | Read |
| GET `/vendors/report` | Supervisor | Per-vendor support status and contracts ending within 90 days |
| PUT `/vendors/{vendor}`, POST `/vendors/models`, PUT `/vendors/models/{id}`, POST `/vendors/contracts`, `/vendors/contracts/{id}/cancel` | Administrator | Maintain |

Writes take the person from the token and use `expectedRevision` (0 to create a profile). Records outside the caller's scope are reported as not found.

## Settings

`FleetManagement:Compliance`: `Enabled`, `InventoryStaleDays` (7), `WarrantyWarningDays` (60), `LeaseWarningDays` (90), `MaxAssets` (5000, bounds the work of one report), `MaxExceptionDays` (180), `SnapshotInterval` (`00:00:00` is off; set for example `1.00:00:00` to save snapshots daily). Invalid values stop startup with all problems listed.

## Data

`fleet.ComplianceException`, `fleet.ComplianceSnapshot`, `fleet.ComplianceSnapshotControl`, `fleet.VendorProfile`, `fleet.ModelLifecycle`, `fleet.SupportContract`. Results are not stored except as snapshots. No row is deleted, and snapshots cannot be updated.

## Not verified

Nothing has been compiled or run: the build environment has no .NET SDK or SQL Server. The SQL stores, the snapshot job and the wiring of `FleetComplianceSource` to the real modules have no automated tests against a database. A report over 5000 or more assets has not been timed. The controls are a starting set: map them to your own policy before relying on the score.
