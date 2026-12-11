# Phase 18: Fleet Management Platform

Status: **18A (asset repository, merged), 18B and 18C (inventory, see [PHASE-18B-18C-INVENTORY.md](PHASE-18B-18C-INVENTORY.md)). 18D and 18E (firmware and configuration, see [PHASE-18D-18E-FIRMWARE-CONFIGURATION.md](PHASE-18D-18E-FIRMWARE-CONFIGURATION.md)). 18F (certificates, see [PHASE-18F-CERTIFICATES.md](PHASE-18F-CERTIFICATES.md)). 18G and 18H (provisioning and decommissioning, see [PHASE-18G-18H-PROVISIONING.md](PHASE-18G-18H-PROVISIONING.md)). 18I and 18N (release and change management, see [PHASE-18I-18N-RELEASE-CHANGE.md](PHASE-18I-18N-RELEASE-CHANGE.md)). 18J and 18M (compliance and vendor management, see [PHASE-18J-18M-COMPLIANCE-VENDORS.md](PHASE-18J-18M-COMPLIANCE-VENDORS.md)). 18K and 18L (fleet health and capacity planning, see [PHASE-18K-18L-HEALTH-CAPACITY.md](PHASE-18K-18L-HEALTH-CAPACITY.md)). 18O (reporting, WPF screens and the guides, see [PHASE-18O-REPORTING.md](PHASE-18O-REPORTING.md)). All fifteen sub-phases are now delivered. Nothing has been compiled or run: see the guides and the production checklist for what is still unverified.**

Phase 18 turns ATM360 from a monitoring and remote-operations platform into a fleet management platform: what we own (assets, hardware, software, firmware, certificates), what state it should be in (configuration, compliance, releases), and how it gets there and out again (provisioning, decommissioning, change control). It extends the existing platform and does not replace any part of it.

## 1. Principles

1. **Extend, do not redesign.** Fleet reuses the agent (inventory facts arrive on the existing agent transport), the Status Projection (live state is read, never recomputed), the REST API (same auth, scope and OpenAPI), the dashboard (new screens in the existing shell) and Remote Operations (the only way anything is ever done *to* an ATM).
2. **Fleet records; Remote Operations acts.** No Phase 18 project can send anything to an ATM. A fleet workflow that needs an action on a terminal (for example "restart a service after a firmware stage") creates a Phase 17 command, which goes through the allow-list, approvals, signing and the prohibited-capability guard unchanged.
3. **No financial function, ever.** Phase 18 stores facts about machines, not about money or customers. It holds no cash, card, PIN, EPP, account or transaction data. The Phase 17 `ProhibitionGuard` and the command allow-list are not relaxed. Phase 18 adds an architecture test (`FleetBoundaryTests`) that fails the build if a fleet assembly references the XFS assemblies, the agent executor or the command signer. See section 8.
4. **Off by default.** `FleetManagement:Enabled` is `false`. Each sub-feature has its own switch under it. Nothing starts, no endpoint is mapped and no job runs until a site turns it on.
5. **Multi-bank from the first column.** Every fleet row carries `BankId`. Every query and every API call is scoped by bank, region and vendor, the same way Phase 17 scopes commands.
6. **Additive database changes.** New schema `fleet`, new scripts numbered from `21_`, re-runnable, no change to an existing table. Existing `core.ATM` keeps its meaning (the live monitored terminal); `fleet.Asset` is the registered physical machine and links to it.
7. **Scale target: 100,000+ ATMs.** Keys are narrow, history is append-only and partition-ready, list endpoints are keyset-paged, jobs work in bounded batches. Sizing is in section 7.

## 2. Vendors

Diebold Nixdorf, NCR, Hyosung, GRG and OKI, plus GenericXfs. Values match `ref.VendorType` (1 to 6). Vendor specifics (model catalogues, firmware naming, certificate profiles, support contracts) live in data and in 18M vendor profiles, not in `if` statements. A sixth vendor is a row, not a code change.

## 3. Sub-phases and delivery plan

| PR | Sub-phase | Project | DB script | Delivers |
|---|---|---|---|---|
| **1** | Architecture + **18A Asset Repository** | `ATM360.AssetManagement` | `21_AssetRepository.sql` | This document, ER diagram, bank/region/site/asset tables, lifecycle state machine, scoping, reconciliation with monitored ATMs, tests |
| 2 | 18B Hardware, 18C Software inventory | `ATM360.Inventory`, `ATM360.Fleet.Sql` | `22_Inventory.sql` | Component and software tables, inventory built from data the platform already collects, change log, version summaries; SQL stores and the first REST endpoints (assets, locations, inventory, reconciliation) |
| 3 | 18D Firmware, 18E Configuration | `ATM360.FirmwareManagement` | `23_Firmware_Configuration.sql` | Firmware catalogue (metadata, hashes, approval, revoke), firmware advice, configuration baselines and drift |
| 4 | 18F Certificates | `ATM360.CertificateManagement` | `24_Certificates.sql` | Inventory, expiry and lifecycle workflow, renewal tracking (no private keys held) |
| 5 | 18G Provisioning, 18H Decommissioning | `ATM360.Provisioning` | `25_Provisioning.sql` | Workflow engine with approvals, checklists, evidence |
| 6 | 18I Release, 18N Change | `ATM360.Provisioning` | `26_Release_Change.sql` | Release trains, rings, change requests, freeze windows |
| 7 | 18J Compliance, 18M Vendor | `ATM360.Compliance` | `27_Compliance_Vendors.sql` | Rules and evidence, vendor and contract records |
| 8 | 18K Fleet health, 18L Capacity | `ATM360.CapacityPlanning` | `28_FleetHealth_Capacity.sql` | Roll-ups over Status Projection, growth and refresh forecasts |
| 9 | 18O Reporting, WPF screens, guides | `ATM360.FleetReporting` | `29_FleetReporting.sql` | Report framework, scheduled reports, dashboard screens, deployment, operations and security guides, production checklist |

Order may change if review shows a better one. Each PR is merged before the next starts.

## 4. Component view

```mermaid
flowchart LR
  subgraph Existing["Existing ATM360 (unchanged)"]
    AG[Agent + transport]
    SP[Status Projection]
    API[REST API / auth / scope]
    DASH[WPF dashboard]
    RO[Remote Operations gateway]
  end
  subgraph Fleet["Phase 18 (all off by default)"]
    AM[ATM360.AssetManagement 18A]
    INV[ATM360.Inventory 18B/18C]
    FW[ATM360.FirmwareManagement 18D/18E]
    CM[ATM360.CertificateManagement 18F]
    PV[ATM360.Provisioning 18G/18H/18I/18N]
    CO[ATM360.Compliance 18J/18M]
    CP[ATM360.CapacityPlanning 18K/18L]
    FR[ATM360.FleetReporting 18O]
  end
  AG -- inventory facts --> INV
  INV --> AM
  FW --> AM
  CM --> AM
  PV --> AM
  CO --> AM
  SP -- read live state --> CP
  AM --> API
  INV --> API
  FW --> API
  CM --> API
  PV --> API
  CO --> API
  CP --> API
  FR --> API
  API --> DASH
  PV -. "creates commands only" .-> RO
  FW -. "creates commands only" .-> RO
  CM -. "creates commands only" .-> RO
  RO --> AG
```

Dotted lines are the only path from Fleet to a terminal, and they end at the Phase 17 command gateway.

## 5. Data model (18A in this PR, rest planned)

Schema `fleet`. Keys are `INT`/`BIGINT` surrogates with a `UNIQUEIDENTIFIER` public id, as in `core`.

```mermaid
erDiagram
  Bank ||--o{ Region : has
  Region ||--o{ Site : has
  Bank ||--o{ Asset : owns
  Site ||--o{ Asset : hosts
  Asset ||--o{ AssetStateHistory : "state changes"
  Asset ||--o{ AssetChange : "field changes"
  Asset }o--o| core_ATM : "monitored as"
  Asset ||--o{ HardwareComponent : "18B contains"
  Asset ||--o{ SoftwareInstall : "18C runs"
  Asset ||--o{ ConfigurationAssignment : "18E has"
  Asset ||--o{ CertificateInstance : "18F holds"
  Asset ||--o{ FirmwareInstall : "18D runs"
  Asset ||--o{ WorkflowInstance : "18G/18H"
  FirmwareImage ||--o{ FirmwareInstall : installed
  SoftwarePackage ||--o{ SoftwareInstall : installed
  Release ||--o{ ReleaseRing : rolls
  ChangeRequest ||--o{ WorkflowInstance : authorises
  ComplianceRule ||--o{ ComplianceResult : evaluated
  Asset ||--o{ ComplianceResult : "18J"
  Vendor ||--o{ Asset : supplies
  Vendor ||--o{ SupportContract : "18M"
```

Entities from 18B on are shown for orientation only. Their tables arrive with their PRs.

### 18A tables (this PR)

| Table | Purpose |
|---|---|
| `fleet.Bank` | Tenant. Every other fleet row belongs to one. |
| `fleet.Region` | Region within a bank (matches `core.ATM.Region` text through `RegionCode`). |
| `fleet.Site` | Physical location: address, country, coordinates, site type, criticality. |
| `ref`-style `fleet.AssetState`, `fleet.OwnershipType` | Small lookup tables. |
| `fleet.Asset` | The registered machine: serial, asset tag, vendor, model, ownership, warranty, state, link to `core.ATM`. |
| `fleet.AssetStateHistory` | Append-only lifecycle trail (who, when, from, to, reason, change reference). |
| `fleet.AssetChange` | Append-only field-level audit of edits. |

Constraints worth knowing: serial is unique per vendor among live assets; asset tag is unique per bank; one asset links to at most one `core.ATM`; rows are never deleted (`DENY DELETE`); a state change and its history row are written by one stored procedure inside one transaction.

## 6. Asset lifecycle (18A)

```mermaid
stateDiagram-v2
  [*] --> Ordered
  Ordered --> Received
  Ordered --> Cancelled
  Received --> InStock
  InStock --> Provisioning
  Provisioning --> Active
  Provisioning --> InStock: rolled back
  Active --> Maintenance
  Maintenance --> Active
  Active --> Decommissioning
  Maintenance --> Decommissioning
  InStock --> Decommissioning
  Decommissioning --> Decommissioned
  Decommissioned --> Disposed
  Active --> Lost
  InStock --> Lost
  Lost --> Active: found
  Lost --> Decommissioned: written off
```

`Provisioning` and `Decommissioning` are entered by the 18G and 18H workflows; until those exist an administrator can move an asset through them directly. Terminal states (`Cancelled`, `Disposed`) never reopen.

## 7. Scale and performance

- 100,000 assets at about 1 KB per row is about 100 MB; state history at 10 changes per asset per year is about 1 million rows a year. Both are small. The load is in 18B/18C (components and installs, tens of millions of rows), which are designed for it in their PRs (narrow keys, filtered indexes, partition-ready on `CapturedUtc`).
- Lists use keyset paging on `AssetId`, never `OFFSET`.
- Reconciliation reads `core.ATM` and `fleet.Asset` in bounded batches and compares in memory by terminal id; it holds no locks across batches.
- Multi-region: `RegionId` and `BankId` lead the covering indexes used by scoped lists.

## 8. Security

- **Authorization.** Same JWT or certificate scheme and roles as the API. Reads: Viewer and above within scope. Writes: a new `FleetAdministrator` policy (arrives with the 18A endpoints in PR 2). Scope is bank, region and vendor; an out-of-scope row looks like a missing row.
- **Segregation of duties.** The person who requests a lifecycle move to `Decommissioning`, `Decommissioned`, `Disposed` or `Lost` cannot be the one who approves it (enforced in the service, tested).
- **Audit.** Every create, edit and state change writes history in the same transaction. History is append-only for every database role.
- **No secrets.** No private keys, passwords, PINs, card or account data are stored. Free-text fields are length-limited and rendered as text.
- **Financial restriction (requirement 8).** Three layers: (1) the model has no field for any financial concept; (2) `FleetBoundaryTests` fail the build if a Phase 18 assembly references `Atm360.Xfs*`, the agent executor or the command signer, so Fleet cannot contain a code path to a device; (3) the only route from Fleet to a terminal is a Phase 17 command, which is still subject to the allow-list and `ProhibitionGuard`. Hardware inventory (18B) records that a card reader or cash dispenser *exists* and its serial and firmware, which is asset information. The inventory tables have no column for cash counts, notes, cassettes' contents or key material, and the API cannot create a command from an inventory record.
- **Banking standards alignment.** Controls map to PCI DSS 4.0 (req. 2, 6, 7, 8, 10, 12), ISO 27001 Annex A (A.5.9 asset inventory, A.8.9 configuration, A.8.32 change) and the bank's change policy. Mapping is guidance, not certification.

## 9. Configuration (18A)

```json
"FleetManagement": {
  "Enabled": false,
  "Assets": {
    "RequireDualApprovalFor": ["Decommissioning", "Decommissioned", "Disposed", "Lost"],
    "AssetTagPattern": "^[A-Z0-9][A-Z0-9\\-]{2,31}$",
    "MaxPageSize": 500
  }
}
```

## 10. What 18A does and does not include

Included: this design, `db/21_AssetRepository.sql`, `ATM360.AssetManagement` (model, lifecycle state machine, validation, scope, service, in-memory store, reconciliation), `ATM360.AssetManagement.Tests` (unit tests and the boundary test).

Not yet included, and planned for PR 2: the SQL Server store, the REST endpoints and `FleetAdministrator` policy, OpenAPI entries, dashboard screens. They are held back so that the model and its rules can be reviewed first. The domain code and tests in this PR were written without a .NET SDK, SQL Server or Windows available, and have not been compiled or run; CI on the pull request is the first build.
