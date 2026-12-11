# Phase 20 roadmap

Written 2026-12-11. Proposal only: no code in this document is built. It extends Phase 18 (fleet management), Phase 19 (packaging) and Phase 17 (remote operations) without changing them, and it must not start before the pilot gates in `docs/xfs-platform/FINAL-VERDICTS.md` are closed, because the first six items all need a real Agent in the field to be worth anything.

## Principles

- Build on existing projects: `ATM360.FirmwareManagement`, `ATM360.Provisioning` (release rings, change model), `ATM360.AssetManagement` (asset, model, warranty field), `ATM360.CapacityPlanning`, `ATM360.CertificateManagement`, and the Phase 19 `deploy/atm` scripts.
- No new XFS, Fleet or Remote Operations design. Distribution rides on the existing Remote Operations command channel and approval flow.
- Every ATM-changing action keeps the existing approval, scope and audit rules (a request, a separate approver, a recorded result).

## Items

### 20.1 Software distribution
**Proposal.** Release rings in `ReleaseService` already decide which ATMs are in which wave. Add a distribution step that turns an approved release into per-ATM install commands, with wave pacing, a stop on failure rate, and automatic halt.
**Depends on.** Agent-only MSI built, signed and rehearsed (A2, A3, A5 in `AGENT-ONLY-MSI.md`); Agent rollback proven; a real mTLS path.
**Delivery plan.** (1) Command type and result reporting in the Agent. (2) Wave engine in `ATM360.Provisioning`. (3) Halt rules and tests with the simulator. (4) Lab pilot on 5 ATMs.
**Effort.** 4 to 6 weeks.

### 20.2 Agent package distribution
**Proposal.** The Agent downloads a signed package from the server, verifies hash and signature, stages it, and hands over to `Install-Atm360AgentOnly.ps1` logic with the existing rollback script as the undo.
**Depends on.** 20.1, code signing, a package store on the server (blob or file share) and a download endpoint with range support.
**Delivery plan.** Package manifest format, store, endpoint, Agent downloader, staged install, health verify (`Verify-Atm360AgentOnly.ps1`), rollback on failed verify.
**Effort.** 3 to 5 weeks, after 20.1 design is agreed. Highest risk of the set: a failed self-update on an unattended ATM.

### 20.3 Remote configuration
**Proposal.** Push `appsettings` fragments (device list, XFS settings, intervals) through the existing configuration approval flow in `ATM360.FirmwareManagement`/`Provisioning`; the Agent validates with `Test-AgentOnlyConfiguration` rules (AGT-001..006) before applying and restores the previous file on failure.
**Depends on.** 20.1 command channel; a schema for the Agent options (today the Agent reads `appsettings.json` directly).
**Effort.** 2 to 3 weeks.

### 20.4 Firmware deployment
**Proposal.** Extend `Firmware.cs` and `FirmwareAdvisor.cs`, which today recommend and track versions, so a vendor firmware package can be scheduled in a ring. ATM360 would not flash devices itself: it would trigger the vendor's own tool and verify the result by status read.
**Depends on.** Vendor-specific procedure per vendor (none documented for any vendor), vendor certification of the affected model, a maintenance window concept per ATM.
**Effort.** 6 to 10 weeks per vendor. Do DN first. Most dangerous item, so last in order.

### 20.5 Model catalog
**Proposal.** Promote the vendor and model fields on `Asset` into a catalog: model, device layout, supported XFS classes, certified firmware set, certification status from `vendor-lab/summary.json`. Used by compliance and by distribution targeting.
**Depends on.** Nothing external. Can start now.
**Effort.** 2 to 3 weeks.

### 20.6 Contract management
**Proposal.** `Asset.WarrantyEndUtc` is the only contract field today. Add contract records (vendor, SLA, term, covered assets, renewal date), linked to assets, with expiry alerts through the existing alerting platform.
**Depends on.** 20.5 (model grouping) is helpful, not required. Business input on which contract fields matter.
**Effort.** 2 to 3 weeks.

### 20.7 Advanced capacity planning
**Proposal.** `ATM360.CapacityPlanning` has calculators today. Add fleet growth forecasts, per-region cash and consumable demand from observed status history, and server capacity forecasts fed by the measured numbers from the performance runbook.
**Depends on.** Real fleet history (months of data) and the performance runbook results (gap G5).
**Effort.** 4 to 6 weeks.

## Order and gating

| Order | Item | Can start | Reason |
|---|---|---|---|
| 1 | 20.5 Model catalog | Now | No external dependency |
| 2 | 20.6 Contract management | Now | Same |
| 3 | 20.3 Remote configuration | After DN pilot starts | Needs real Agent config feedback |
| 4 | 20.1 Software distribution | After MSI built and rehearsed | Needs a proven package |
| 5 | 20.2 Agent package distribution | After 20.1 | Needs the wave engine |
| 6 | 20.7 Capacity planning | After 3 months of pilot data | Needs data |
| 7 | 20.4 Firmware deployment | After DN certification | Highest risk |

## Recommendations (Project, File, Class, Change, Reason, Effort)

| # | Project | File | Class | Change | Reason | Effort |
|---|---|---|---|---|---|---|
| R1 | `ATM360.AssetManagement` | new `ModelCatalog.cs` | `ModelCatalogEntry` | Catalog record and store | 20.5 | 2 to 3 weeks |
| R2 | `ATM360.AssetManagement` | new `Contracts.cs` | `ServiceContract` | Contract record linked to asset | 20.6 | 2 to 3 weeks |
| R3 | `ATM.Agent.Hosting` | new `Commands/InstallPackageCommand.cs` | `InstallPackageCommand` | Download, verify, stage, install, verify, roll back | 20.2 | 3 to 5 weeks |
| R4 | `ATM360.Provisioning` | `ReleaseService.cs` | `ReleaseService` | Wave pacing and halt on failure rate | 20.1 | 2 weeks |
| R5 | `ATM360.FirmwareManagement` | `FirmwareAdvisor.cs` | `FirmwareAdvisor` | Maintenance window and vendor tool hook | 20.4 | 6 to 10 weeks per vendor |

## What this roadmap does not claim

Effort figures are estimates by the author, not measured against this team's velocity. Nothing here was built or compiled.
