# ATM360 shared XFS platform: architecture (Phase 15D)

Status: implemented in part. `XFS.Platform` exists and the XFS Explorer already runs on it. The Agent has not been moved yet (needs approval, see 05-MIGRATION-REVIEW.md).

## 1. What changed and why

The DN200V field test showed that four things are vendor or machine specific and were scattered over the code: where `msxfs.dll` is, which message numbers the manager posts events with, which WFSOpen version encoding it accepts, and how a status word is read. The Explorer found them out, the Agent still has the old guesses. `ATM360.Xfs.Platform` (assembly `XFS.Platform`, `src/Xfs/XFS.Platform`) is now the one place that knows them.

## 2. Project structure

The request names eight areas. Most already exist as projects, so only three areas were missing. They became one assembly with folders, because a project per folder would have been eight projects of about 100 lines each.

| Area | Where it lives | Status |
|---|---|---|
| Core | `src/Xfs/XFS.Contracts`, `XFS.Core` (manager, session, options) | exists |
| Native | `src/Xfs/XFS.Native` (P/Invoke, `ReadOnlyNativeApi` in Explorer) | exists |
| Events | `src/Xfs/XFS.Events` (decoders, queue, dispatcher) | exists |
| Discovery | `XFS.Platform/Discovery` (`IXfsEnvironmentDiscovery`, `IXfsFileProbe`, DLL search) | **new** |
| Profiles | `XFS.Platform/Profiles` (`IXfsVendorProfile`, six profiles, resolver) | **new** |
| Mapping | `src/Devices/ATM.Devices.Xfs` (status and event translators) | exists, still branches on `VendorType` (see audit) |
| Diagnostics | Explorer only (`tools/XfsExplorer/src/Diagnostics`) and `Atm360.Xfs.Platform.Negotiation` | partly new |
| Configuration | `XFS.Platform/Configuration` (`XfsPlatformOptions`, validator) | **new** |

New files:

```
src/Xfs/XFS.Platform/
  Configuration/XfsPlatformOptions.cs, XfsPlatformOptionsValidator.cs
  Discovery/XfsEnvironmentDiscovery.cs        (IXfsEnvironmentDiscovery, IXfsFileProbe, IXfsVendorHintSource)
  Negotiation/XfsVersionNegotiator.cs         (IXfsVersionNegotiator)
  Profiles/IXfsVendorProfile.cs, XfsVendorProfileBase.cs, XfsVendorProfiles.cs, XfsVendorProfileResolver.cs
  XfsPlatformServiceCollectionExtensions.cs   (AddXfsPlatform)
tests/XFS.Platform.Tests/                     (31 tests)
```

## 3. Dependency graph

```
ATM.Devices.Abstractions        (VendorType, no dependencies)
XFS.Contracts  <-- XFS.Native, XFS.Events
XFS.Core  (refs Contracts, Native, Events)
XFS.Platform  (refs Contracts, Core, Devices.Abstractions)          <-- NEW
ATM.Devices.Xfs  (translators; refs Contracts, Core, Abstractions)
ATM.Devices.Vendors  (adapters; will ref XFS.Platform: migration step M4)
Consumers: ATM360.Agent, ATM360.XfsExplorer.*, ATM360.VendorCertification (M6), ATM360.XfsSimulator (M7)
```

Rules: `XFS.Platform` never references a consumer, never references `ATM.Devices.Xfs` or `ATM.Devices.Vendors`, has no registry or WPF code, and does not call `msxfs.dll` itself. It takes a file probe and hint sources from the host, so it runs and is tested on Linux.

## 4. Shared environment discovery (Rule 4)

`IXfsEnvironmentDiscovery.Discover()` returns `XfsEnvironment`: DLL path, DLL version and company, the full list of locations tried (for the report), the resolved vendor profile with its evidence, and warnings. Results are cached for `Xfs:DiscoveryCacheSeconds` (default 300); `Discover(refresh: true)` forces a new search.

One DLL search order for every consumer:

1. `Xfs:DllPath`
2. environment variable `ATM360_XFS_DLL`
3. `SysWOW64\msxfs.dll`
4. `System32\msxfs.dll`
5. `Xfs:CustomVendorPaths` (folder or file)
6. `Xfs:AdditionalDllPaths` (default holds `C:\ProBase\bin\msxfs.dll`, the DN200V location)
7. `msxfs.dll` on PATH

Before this change the Explorer had two different orders (`XfsManagerLocator` and `EnvironmentDiscoveryOptions.XfsDllCandidates`) and the Agent had a third (`XfsLibraryResolver`, one override or the OS search). The Explorer now has one.

Vendor evidence comes from the DLL company string, the DLL path, vendor folders from configuration, and any `IXfsVendorHintSource` the host adds (the Explorer adds registry provider and DLL names). Not yet shared: the registry scan itself (`XfsRegistryScanner`, `IRegistryReader`) stays in the Explorer for now. It depends on Explorer models (`LogicalServiceInfo`, `DeviceClassId`). Moving it is step M3. Until then `Xfs:RegistrySearchRoots` is validated and carried in the options but the scanner still has its fixed list (HKLM `SOFTWARE\XFS`, HKLM `WOW6432Node\XFS`, HKU `.DEFAULT\XFS`, HKCU `XFS`).

## 5. Version negotiation

`IXfsVersionNegotiator.NegotiateAsync(key, ranges, attempt)` tries the ranges in the order the profile gives, retries only on version errors (-2, -3, -44 to -47), remembers the range that worked per key and tries it first next time, and keeps the attempt log (`LastAttempts`). Other errors (for example -43 service not found) stop at once. This is what prevents a bare -47 reaching the user.

Compatibility matrix (profile `Compatibility`):

| Vendor | Manager | WFSStartUp | WFSOpen | Evidence |
|---|---|---|---|---|
| DN (ProBase) | "Version 3.00: XFS API v2.00 to v3.50", msxfs.dll 1.12.0.2 | default words accepted | **swapped words** needed (default gives -47) | DN200V 2026-12-11, 11 of 11 services opened |
| NCR, Hyosung, GRG, OKI, Generic | unknown | documented encoding first | documented first, then swapped, then wide | none: to be certified |

Open item: the Explorer uses the negotiator for WFSOpen only. `WFSStartUp` goes through `XfsManager.StartAsync` with `XfsOptions.ManagerVersions`; the profile already carries `StartUpVersionAttempts`, wiring them into `XfsManager` is M5.

## 6. Vendor profiles (Rules 2, 5, 6)

A profile (`IXfsVendorProfile`) is code. It holds: id, display name, `VendorType` (selects the translators), detection tokens, `FieldVerified`, `EventMessages` (message number map), `OpenVersionAttempts`, `StartUpVersionAttempts`, `Compatibility`, and `XfsCapabilityRules` (card reader pushes idle events, SIU aux tamper is reliable, CDM is authoritative for the safe door).

`XfsVendorProfileBase` carries the documented defaults, so a vendor overrides only what differs. `DieboldNixdorfProfile` overrides event map, open attempt order, compatibility and capabilities, all from the DN200V findings. NCR, Hyosung, GRG, OKI override nothing but their detection tokens and are marked `FieldVerified = false`.

Resolution (`XfsVendorProfileResolver`): override from `Xfs:VendorOverride`, else exactly one vendor with evidence, else Generic. Two vendors with evidence returns Generic and a warning. Short all-letter tokens (ncr, grg, oki) must stand alone, so "token" does not match "oki".

Resolution flow: Environment Discovery, then Vendor Detection, then Profile Resolution, then Translator Selection (`profile.Vendor` into `TranslationContext`), then Canonical Model. Business logic asks the profile, never the vendor name (see 03-PROFILE-GOVERNANCE.md).

## 7. Translation layers

`IStatusTranslator` and `IEventTranslator` already exist in spirit as `ATM.Devices.Xfs` (`CardReaderTranslator`, dispenser, printer, PIN, SIU, deposit; `NotificationTranslator`, `XfsEventDecoderRegistry`). They are not renamed in this phase because the Agent and the 150 translator tests depend on them. What the platform adds is the selector, `profile.Vendor`. The two remaining vendor branches in the translators (`Translators.cs` line 63 DN card reader, line 499 DN SIU) should become capability rules (`CardReaderMediaWordLayout`, `SiuAuxTamperIsReliable`). The SIU rule exists in the profile already but the translator still tests `ctx.Vendor`. That is M8, 2 days, production code, needs go-ahead.

Unknown handling: unknown raw values are kept (`extra.*` signals, `Unknown` states), never dropped. Mapping audit: Explorer exports raw words next to the decoded value. Missing: translators for barcode reader, item processing module, vendor dependent mode; these are reported as "no translator" in the Explorer.

## 8. Certification framework

Exists: `ATM360.VendorCertification` with `Catalog` (test cases), `Lab` (folders, results), `Evaluator` (verdict rules), `Reports`, `Matrices`. Requested interfaces map to it as follows:

| Requested | Today | Step |
|---|---|---|
| `ICertificationRule` | rules are inside `Evaluator` (static) | C1: extract one rule per acceptance criterion, 2 days |
| `ICertificationProvider` | `Catalog.For(vendor)` | C2: interface over Catalog and Explorer checklists (`DnProBaseValidator`), 1 day |
| `ICertificationRunner` | `Program` commands (init, evaluate, report) | C3: runner class, 1 day |

Pipeline: Explorer export (Environment, Registry, StatusCaptures, EventCaptures) lands in `vendor-lab/<vendor>/` folders, the runner loads `results.json` and evidence (SHA-256 per file via `EvidenceRef`), rules produce outcomes, `Reports` writes compliance outputs. Done in a later PR: `ICertificationRule`, `ICertificationProvider`, `ICertificationRunner` (`Rules.cs`). The runner runs the existing `Evaluator` unchanged and then adds rule findings (Blocker, Condition, DataIssue); with no rules the verdict is identical. `ProfileEvidenceRule` (a FieldVerified profile needs captures in its lab folder) exists but is not in the default set, so no current verdict changes. The evaluator's own checks are not yet split into rules; do that once the NCR run shows which checks differ per vendor.

## 9. vendor-lab layout

`Lab.Scaffold()` now creates, for DN, NCR, Hyosung, GRG and OKI: `Environment`, `Registry`, `StatusCaptures`, `EventCaptures`, `Mappings`, `Certification`, `Firmware`, `Screenshots`, `ValidationReports` next to the existing `evidence`, `testcases.json`, `procedure.md`, `results.json`, `pilot.json`. Workflow: `vendor-lab/LAYOUT.md`.

## 10. Migration plan

| Step | Work | Project and class | Effort | Needs go-ahead |
|---|---|---|---|---|
| M1 | Shared project, discovery, negotiator, profiles | `XFS.Platform` | done | no |
| M2 | Explorer uses locator, vendor detection, negotiator | `ExplorerXfsHost`, `EnvironmentDiscovery`, `XfsManagerLocator` | done | no |
| M3 | Move registry scan (`IRegistryReader`, `XfsRegistryScanner`, models) to `XFS.Platform` and honour `Xfs:RegistrySearchRoots` | `XfsRegistryScanner`, `Registry.cs` | 2 days | no |
| M4 | `ATM.Devices.Vendors` detection tokens come from profiles; delete the duplicate token list | `VendorProfile.cs` | 1 day | yes (Agent) |
| M5 | Agent: use discovery for DLL, profile event map and open attempts; `XfsManager.StartAsync` uses profile startup attempts | `XfsLibraryResolver`, `XfsServiceCollectionExtensions`, `XfsManager` | 3 days | yes |
| M6 | VendorCertification reads Explorer exports | `Lab`, `Evaluator` | 2 days | no |
| M7 | Simulator replays profiles (DN swapped words, +21/+23 events) | `ATM360.XfsSimulator` | 2 days | no |
| M8 | Translators use capability rules instead of `ctx.Vendor == DN` | `Translators.cs` | 2 days | yes |
