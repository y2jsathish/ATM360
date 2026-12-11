# Multi-vendor go-live readiness

Status of each vendor against what has actually been observed, not what the code is expected to do. Written 2026-12-11. Builds on `06-NCR-HYOSUNG-READINESS.md`, `08-GO-NO-GO.md`, `docs/checklists/03-VENDOR-READINESS-CHECKLIST.md` and the `vendor-lab/` folders. Those documents are not repeated here.

**What was and was not run.** This document is written from repository files and the DN200V captures under `vendor-lab/DN/`. Nothing in this pull request was compiled or executed in the authoring sandbox (no .NET SDK, Windows or PowerShell). Vendor statements below are either field evidence (named file) or marked as unverified.

## 1. Status definitions

| Status | Meaning |
|---|---|
| Validated | The Agent has run on the vendor's hardware, the lab certification passed (at least 95% of applicable cases, all mandatory cases closed) and a field pilot met the thresholds in `vendor-lab/acceptance-criteria.json`. |
| Partially Validated | The Agent or Explorer has run on real vendor hardware and produced evidence, but at least one of the three conditions above is open. |
| Unvalidated | No run on real vendor hardware. Only a registry profile exists. |

No vendor is Validated today.

## 2. Vendor Readiness Matrix

| Vendor | Status | Evidence we have | Field evidence still required | Certification required | Risk |
|---|---|---|---|---|---|
| Diebold Nixdorf (DN) | **Partially Validated** | One DN200V (ProBase, Windows 10 19044), 2026-12-11. Explorer read-only run: manager `C:\ProBase\bin\msxfs.dll` 1.12.0.2, 13 logical services, 11 of 11 opened and read (`vendor-lab/DN/Mappings/FIELD-FINDINGS-DN200V-2026-12-11.md`). Agent run of about one minute: 4 devices connected, 45 events received, 0 dropped, 0 journal failures (`vendor-lab/DN/EventCaptures/agent-heartbeat.json`). Safe door and dispenser events captured (`events.md`). | Card reader status decode (media 2 and retain bin 2 on an idle reader; not trusted). CIM vs CDM safe door disagreement. Tamper sensor confirmation. Event registration over hours. 24-hour soak. XFS manager stop and restart. 200 transactions with the ATM application running. Capability reads. Second model and second ProBase version. Pilot on at least 5 ATMs for at least 14 days. | Full DN catalogue: 54 applicable cases, 44 mandatory. Today 0 passed (`vendor-lab/summary.json`), blocked first by an incomplete lab environment block. | **Medium** |
| NCR (APTRA) | **Unvalidated** | Profile only: tokens `ncr`, `aptra`, `FieldVerified` false (`XfsVendorProfiles.cs`). Assumption audit and test plan T1 to T9 in `06-NCR-HYOSUNG-READINESS.md`. | Everything. First: the Explorer on a real NCR ATM (manager DLL location and bitness, registry layout, version negotiation, status layouts). | Full NCR catalogue plus pilot. | **High** |
| Hyosung (MoniPlus) | **Unvalidated** | Profile only: tokens `hyosung`, `nautilus`, not field verified. Same plan T1 to T9. | Everything. Known open question: whether MoniPlus keeps its configuration outside the XFS registry keys the discovery reads. | Full Hyosung catalogue plus pilot. | **High** |
| GRG | **Unvalidated** | Profile token `grg` only. No test plan, no researched stack facts in the repository. | Everything, plus first producing a plan of the kind that exists for NCR and Hyosung. | Catalogue plus pilot. | **High** |
| OKI | **Unvalidated** | Profile token `oki` only. No test plan, no researched stack facts. | As GRG. | Catalogue plus pilot. | **High** |

### Why DN is Partially Validated and not Validated

Good: the loader, discovery, version-swap workaround, open, read and event delivery all worked on real hardware, and the Agent stayed read-only with respect to the devices. Not yet good enough to call it Validated:

1. A single ATM and a single model. Everything DN-specific that was found (DLL path, swapped version words, event window messages, HKU logical services) is a property of this ProBase image and may differ on others.
2. The Agent ran for about a minute. A soak, a manager restart and a transaction-interference test are the cases most likely to expose a real defect, and none has run.
3. The card reader decode would raise a false jam alert in production until the reader is checked with a card inserted and removed.
4. Certification workbook is 0 of 54, and `pilot.json` is all zeros.

### Why the others are not "almost ready"

The platform code is vendor-neutral, so porting effort is expected to be small, but that is a hypothesis. On DN, six separate real-hardware surprises (section 2 of the field findings) each stopped the first run. Expect the same order of surprises on each new vendor.

## 3. Vendor Certification Plan

The same four stages apply to every vendor. Pass criteria are the existing ones in `vendor-lab/acceptance-criteria.json`; nothing here changes them.

| Stage | What | Entry | Exit | Evidence kept |
|---|---|---|---|---|
| 0. Environment | Fill the lab `environment` block: ATM model, firmware, XFS manager, SP, Windows, ATM360 build | Access to one ATM | `validate` shows no environment blocker | `results.json` |
| 1. Explorer run | Plan T1 to T9: locate the manager DLL, read the registry, open every service, read every status, capture raw bytes, stay read-only | Stage 0 | Every service opened and read, or each failure explained; decode of each device class compared with the vendor's own tool | `vendor-lab/<vendor>/StatusCaptures`, `Mappings`, Explorer safety audit |
| 2. Agent run | Run `ATM360.Agent.exe --discover-devices` first, then the Agent for 24 hours alongside the ATM application, XFS manager restart, 200 transactions | Stage 1 clean; open decode defects closed | Cases GEN-004, GEN-005 and GEN-006 pass; no false alert in 24 hours | Agent log, heartbeat, event journal, `EventCaptures` |
| 3. Catalogue | Run every applicable case (physical fault injection: jam, low, empty, door, removal) and record each with tester, time and evidence hashes | Stage 2 | At least 95% of applicable cases pass; all mandatory cases closed | `results.json`, `report` output |
| 4. Pilot | At least 5 ATMs for at least 14 days with ATM360 beside the vendor's own monitoring | Stage 3 | At most 0.01 mismatches per ATM-day, at most 0.05 false alerts per ATM-day, 0 missed faults | `pilot.json` |

Order for the vendors: DN completes stages 1 to 4 first, because it is the only vendor with a working run to extend. NCR and Hyosung start at stage 0 in parallel once a lab ATM is available for each. GRG and OKI start by writing a stack assessment equivalent to `06-NCR-HYOSUNG-READINESS.md`, which does not exist today.

### DN: remaining work to reach Validated

| Step | Action | Needs | Effort |
|---|---|---|---|
| D1 | Card reader passive test: status with no card, card inserted, card removed; send exports | Physical access, one test card | 0.5 day |
| D2 | Check the physical safe door and cabinet to settle CIM vs CDM and tamper | Physical access | 0.5 day |
| D3 | Fill the environment block (model, firmware, build); re-run `validate` | Anyone with the ATM | 0.25 day |
| D4 | 24-hour Agent soak with the ATM application | ATM out of service for tests | 1 day plus review |
| D5 | XFS manager restart test (GEN-004) | Operational permission | 0.5 day |
| D6 | 200 transactions with the Agent running (GEN-006) | Test cards, cash | 1 day |
| D7 | Fault injection cases for card reader, dispenser, printer, SIU | Lab ATM | 3 to 5 days |
| D8 | Second DN model or ProBase version | A second ATM | Depends on access |
| D9 | Pilot, at least 5 ATMs for 14 days | Customer agreement | 3 weeks including setup |

## 4. Recommendations (Project, File, Class, Change, Reason, Effort)

| # | Project | File | Class | Change | Reason | Effort |
|---|---|---|---|---|---|---|
| V1 | `ATM.Agent.Hosting` | `DeviceDiscovery.cs` | `DeviceDiscoveryReport` | Add an optional `--discover-devices --json` output so the report can be attached to `vendor-lab/<vendor>/Registry` automatically | Stage 1 evidence should not be copied by hand | 0.5 day |
| V2 | `XFS.Platform` | `Profiles/XfsVendorProfiles.cs` | `XfsVendorProfiles` | Leave `FieldVerified` false for every vendor except DN until stage 2 passes; add a unit test that fails if another vendor is flipped without a matching `vendor-lab/<vendor>/summary` entry | Keeps the profile honest | 0.5 day |
| V3 | `ATM360.Status` (IDC translator) | the card reader decode used by the Agent | IDC status translator | After D1, change the media and retain bin mapping for DN only if the evidence shows a different numbering; put it in the DN profile, not in shared code | A false jam alert is the main known DN defect | 1 day after D1 |
| V4 | Vendor lab tooling | `vendor-lab/scripts` | n/a | Add a `GRG` and `OKI` stack assessment template | No plan exists for these two | 1 day each |
| V5 | `tests/XFS.Core.Tests` | new `VendorProfileHonestyTests.cs` | n/a | See V2 | Same | 0.5 day |

## 5. Open question: minimum Windows on vendor ATMs

Neither .NET 8 nor .NET 10 runs on Windows older than Windows 10 1607 (see `docs/deployment/NET-PLATFORM-DECISION.md`). Any NCR, Hyosung, GRG or OKI ATM on Windows 7 or 8.1 cannot run the self-contained Agent at all. The OS version of each target estate should be collected before stage 0, because it would change the plan rather than just delay it.

## 6. Verdicts from this document

| Vendor | Ready for |
|---|---|
| DN | Stages 2 and 3 in a lab. Not ready for a production pilot until D1 to D6 are closed. |
| NCR | Stage 0 and the Explorer run only. Not ready for certification of the Agent. |
| Hyosung | Same as NCR. |
| GRG, OKI | Not ready for anything beyond writing a stack assessment. |

The five requested final verdicts are given in the last pull request of this series, after the checklist and roadmap.
