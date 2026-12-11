# Phase 18D and 18E: firmware repository and configuration management

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: needs `FleetManagement:Enabled` and `FleetManagement:Firmware:Enabled`. Project: `ATM360.FirmwareManagement`. Script: `db/23_Firmware_Configuration.sql`.

## 18D Firmware repository

The catalogue is **metadata**. The firmware file stays in the bank's own secure store; the record keeps where (`StorageRef`), the SHA-256, the size, the vendor, the part class, an optional maker, a model pattern (`*` is the only wildcard), the version and an optional minimum version to install over.

```mermaid
stateDiagram-v2
  [*] --> Draft: register
  Draft --> Approved: approve (a different person)
  Approved --> Deprecated: reason
  Approved --> Revoked: reason
  Deprecated --> Revoked: reason
```

- Approval is by an **authenticated caller other than the creator**; the API takes the approver from the token, never from the request body. The database also refuses `ApprovedBy = CreatedBy`.
- A deprecated release is still valid but never recommended. A revoked release is flagged wherever it is running.
- **Advice** (`GET /fleet/firmware/advice`, Supervisor) compares current inventory with approved releases and reports: `Outdated` (a newer approved release exists), `NeedsIntermediate` (the part is below that release's minimum starting version), `RunningRevoked` (highest priority) and `UnknownVersion`. It never starts an update. Doing one is a separate approved operation through Remote Operations in 18I.

## 18E Configuration management

A **baseline** says which software and firmware versions assets in a scope should have. Scope is any combination of bank, region, vendor and model pattern. Rules are of two kinds: `SoftwareVersion` (subject `Kind|Name`, e.g. `Bios|BIOS AMI`) and `FirmwareVersion` (subject `Class|ModelPattern`, e.g. `ReceiptPrinter|*`), with an operator (`Exactly`, `AtLeast`, `AtMost`, `OneOf`) and a severity.

- Rules cannot be edited after creation; make a new baseline. A baseline is approved by someone other than its creator, can be retired, and only Approved baselines are evaluated.
- **Drift** (`GET /assets/{id}/drift`, `GET /fleet/drift`) compares each asset's current inventory (from 18B/18C) with the baselines that cover it: `Compliant`, `Drifted`, or `NotReported` (the item was not reported, so nothing is claimed).
- Baselines carry versions only. They hold no settings, no keys and nothing about cash, cards, PINs or accounts, and the model and script are checked for that by tests. Nothing here changes a setting on a terminal.

## Endpoints (under `/api/v1/fleet`)

| Route | Role |
|---|---|
| `GET /firmware`, `GET /firmware/{id}` | Viewer |
| `POST /firmware`, `/firmware/{id}/approve`, `/firmware/{id}/retire` | Administrator |
| `GET /firmware/advice` | Supervisor |
| `GET /baselines`, `GET /baselines/{id}`, `GET /assets/{id}/drift` | Viewer (drift is limited to the caller's scope) |
| `POST /baselines`, `/baselines/{id}/approve`, `/baselines/{id}/retire` | Administrator |
| `GET /drift` | Supervisor |

## Limits and honest gaps

- Advice and fleet drift read at most 500 assets by default (2,000 maximum, `take`) and say when they truncated. They loop per asset; at 100,000 assets they need a database-side roll-up (planned with 18K fleet health).
- The catalogue and baselines are global, not per bank. If banks must not see each other's baselines, a bank column is needed; say so in review if that matters now.
- Baselines cover versions only. Real settings (for example agent configuration values) are not collected by the platform today, so they are not modelled.
- Not verified: nothing was compiled or run, `db/23` has not been run on SQL Server, and the SQL stores have no automated tests.
