# Phase 18G and 18H: ATM provisioning and decommissioning

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: needs `FleetManagement:Enabled` and `FleetManagement:Provisioning:Enabled`. Project: `ATM360.Provisioning`. Script: `db/25_Provisioning.sql`.

## What it is

A **case** walks one asset through a lifecycle change with a checklist and a second person's approval. It records who confirmed what, and it moves the asset's *recorded* state through `AssetService` (18A), so scope, version checks, history and the dual-control rule there still apply. This closes the gap left in 18A: the asset state endpoint still refuses moves that need a second approver, because it cannot trust an approver named in a request body. A case takes that person from their own login.

## What it is not

- It **never contacts a terminal**, installs software, changes a setting or runs a remote operation. Every checklist step is a person confirming something was done. The project references only the asset module, and a test checks that.
- It holds nothing about cash, cards, PINs or accounts. Checklist wording, the model and the script are checked by tests.
- Provisioning a machine here does not change what the platform monitors. Linking the terminal is the existing 18A step.

## Provisioning (18G)

```mermaid
stateDiagram-v2
  [*] --> Open: open (asset InStock to Provisioning)
  Open --> Completed: all steps done, finished by a different person (asset to Active)
  Open --> Cancelled: reason (asset back to InStock)
```

Steps: site ready, hardware verified, software and firmware match the approved baseline, certificate recorded (18F), terminal linked, monitoring confirmed. The **terminal linked** step is checked against the asset record, not taken on trust. Becoming Active also needs a terminal id under the 18A rules.

## Decommissioning (18H)

```mermaid
stateDiagram-v2
  [*] --> Open: request (nothing moves yet)
  Open --> Approved: a different person approves (asset to Decommissioning)
  Open --> Cancelled: reason
  Approved --> Completed: all steps done, finished by someone other than the opener (asset to Decommissioned)
  Completed --> Completed: dispose, by someone other than the opener (asset to Disposed)
```

Steps: service tickets closed, alerting suppressed or retired, certificates revoked by the CA team (see 18F), storage wiped or destroyed, machine physically removed, vendor told. The checklist is worked after approval. Once approved, a request cannot be cancelled, because the asset lifecycle has no way back from Decommissioning. Disposal makes the serial number and tag free to register again and locks the record against edits (18A).

Three separate gates need a second authenticated person: approving the request, completing the case, and disposal. The opener may never be that person. The database repeats this (`ApprovedBy`, `CompletedBy` and `DisposedBy` differ from `OpenedBy`).

## Two stores, not one transaction

The asset write and the case write are in different stores. Each step moves the asset first and then saves the case. If the second write fails, the asset has moved but the case has not. Repeating the same action is safe: a step accepts an asset that is already in the target state. A case write that loses a race returns a conflict and nothing else changes.

## Endpoints (under `/api/v1/fleet/cases`)

| Method and path | Role | Purpose |
|---|---|---|
| GET `/` | Viewer | List with filters (bank, region, kind, state, assetId), keyset paging by `after` |
| GET `/{id}` | Viewer | Case with its checklist |
| GET `/{id}/events` | Viewer | Append-only history |
| POST `/` | Administrator | Open (`kind`: Provisioning or Decommissioning, `assetId`, `reason`) |
| POST `/{id}/steps/{key}` | Administrator | Confirm a step (`note`, `expectedRevision`) |
| POST `/{id}/approve` | Administrator | Decommissioning only |
| POST `/{id}/complete` | Administrator | Needs every step done |
| POST `/{id}/cancel` | Administrator | `reason`, `expectedRevision` |
| POST `/{id}/dispose` | Administrator | After a completed decommissioning case |

A case outside the caller's scope is reported as not found. Only one case can be active per asset (also a unique index).

## Not verified

Nothing here has been compiled or run: the build environment has no .NET SDK or SQL Server. Known gaps: no automated test of the SQL store; any Administrator other than the opener can approve (no per-bank approver list); checklists are fixed, not configurable; there is no link yet to 18N change records.
