# Phase 18I and 18N: release management and change management

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: the same switch as 18G/18H, `FleetManagement:Provisioning:Enabled` (with `FleetManagement:Enabled`). Project: `ATM360.Provisioning`. Script: `db/26_Release_Change.sql`.

## What it is

- **Change requests (18N):** a record of what someone wants to change, the bank (and optionally region and vendor) it covers, a planned window, and who approved it.
- **Freeze windows (18N):** periods in which changes are not approved and release rings are not started.
- **Release plans (18I):** what a release contains, which approved change authorises it, and the **rings** it rolls through (for example pilot, one region, everyone).

## What it is not

- It **does not install, push or change anything on a terminal**. A ring is a recorded step: the work is done elsewhere (for example a Phase 17 Remote Operations command, which keeps its own allow-list, approvals and signing, or a vendor tool) and a person records the result here.
- Phase 17 is unchanged. Freeze windows are checked by change approval and by starting a ring. They are **not** enforced inside Remote Operations.
- No financial wording or fields (tested).

## Change lifecycle

```mermaid
stateDiagram-v2
  [*] --> Draft
  Draft --> Submitted: submit
  Submitted --> Approved: a different person approves
  Submitted --> Rejected: a different person, with a note
  Approved --> Implemented: closing note
  Approved --> Failed: closing note
  Draft --> Cancelled: reason
  Submitted --> Cancelled: reason
  Approved --> Cancelled: reason
```

- The reference is `CHG-` and the sequence number. A change is not edited after creation: cancel it and raise a new one.
- Types: Standard, Normal, Emergency. A **normal or standard change cannot be approved if its window overlaps a freeze** that covers its bank and region. An **emergency change can**, but needs a note, and is flagged `overridesFreeze`.
- Scope: a change with no region or vendor covers them all, and can be raised or seen only by someone whose scope does not limit region or vendor.

## Freeze windows

Bank and region are optional (none means every bank, no region means the whole bank). Creating or cancelling one needs a scope that covers everything it freezes. A freeze is cancelled, never deleted.

## Release lifecycle

```mermaid
stateDiagram-v2
  [*] --> Draft
  Draft --> Approved: a different person approves (change approved, items verified)
  Approved --> InProgress: start a ring
  InProgress --> InProgress: ring done
  InProgress --> Completed: last ring done
  InProgress --> Halted: a ring fails
  Draft --> Cancelled
  Approved --> Cancelled
  Halted --> Cancelled
```

- **Approval** needs a second person, an Approved change for the same bank, and every item to check out. A Firmware item must name an Approved firmware image and a Baseline item an Approved baseline (by id, through the 18D/18E catalogue). Other items are free text. Without the catalogue enabled, only Other items are accepted.
- **Starting a ring** needs: the release Approved or InProgress; no other ring active; earlier rings Done; the previous ring's soak time over; the authorising change still Approved and the time inside its planned window; and no freeze window now (an emergency change that was approved in a freeze may proceed).
- A failed ring halts the release. It can only be cancelled. Version names are unique per bank unless the earlier release was cancelled.

## Endpoints (under `/api/v1/fleet`)

| Path | Role | Purpose |
|---|---|---|
| GET `/changes`, `/changes/{id}`, `/changes/{id}/events` | Viewer | Read |
| POST `/changes`, `/changes/{id}/submit`, `/decide`, `/close`, `/cancel` | Administrator | Raise, submit, decide, close, cancel |
| GET `/freezes` | Viewer | Upcoming and current freezes |
| POST `/freezes`, `/freezes/{id}/cancel` | Administrator | Create, cancel |
| GET `/releases`, `/releases/{id}`, `/releases/{id}/events` | Viewer | Read |
| POST `/releases`, `/{id}/approve`, `/{id}/rings/{no}/start`, `/complete`, `/fail`, `/{id}/cancel` | Administrator | Plan and run |

Every write takes the person from the token and uses `expectedRevision`. Records outside the caller's scope are reported as not found.

## Data

`fleet.ChangeRequest`, `fleet.FreezeWindow`, `fleet.Release`, `fleet.ReleaseItem` (written once), `fleet.ReleaseRing` and the append-only `fleet.ChangeReleaseEvent`. The script repeats the second-person rules (`DecidedBy <> RequestedBy`, `ApprovedBy <> CreatedBy`). No row is deleted.

## Not verified

Nothing has been compiled or run: the build environment has no .NET SDK or SQL Server. The SQL stores and `CatalogueItemVerifier` have no automated tests. Ring work happens outside the platform, so a ring marked done is only as true as the person's word. Freeze windows are not enforced in Remote Operations.
