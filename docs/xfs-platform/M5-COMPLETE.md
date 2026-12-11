# M5: Agent migration to the shared XFS platform, completion review

Date: 2026-12-11. Scope: `src/Host/*` (ATM360.Agent and its libraries), `src/Xfs/*`, `src/Devices/*`. Fleet, Remote Operations and the XFS Platform design are not touched.

**Verdict: M5 is functionally complete in source.** The Agent now uses the same discovery, vendor profile, version negotiation, event map and registry reader as the XFS Explorer. What is left is small hardening and test work (R3 to R6 below). This review was done by reading the source on `main`; **nothing was compiled or run** (the sandbox has no .NET SDK and no Windows), and **no DN200V test was run for this review**. DN200V remains the only field-verified vendor (see FIELD-FINDINGS-DN200V-2026-12-11.md in the project files).

## Method

Grep of `src/Host`, `src/Xfs/XFS.Core`, `XFS.Native`, `XFS.Events`, `src/Devices` for `msxfs`, `ProBase`, `WOW6432`, `WOSA`, vendor names and message numbers, then each hit read in context. Compared with `04-HARDCODED-ASSUMPTION-AUDIT.md` and `05-MIGRATION-REVIEW.md`, which were written before PRs 55 to 64 merged.

## What the old audit listed and where it stands now

| Audit row | Was | Now (evidence in source) |
|---|---|---|
| 6, 9 event numbers | Documented map for every machine | `Composition.AddAtm360Agent`: `o.EventMessages = profile.EventMessages` |
| 11 DLL path | single override, no ProBase | `n.LibraryPath = xfsEnvironment.DllPath`; the DLL folder is put on PATH |
| 12 WFSOpen words | unswapped | `XfsDeviceFactory` takes `OpenVersionAttempts` from the profile through `IXfsVersionNegotiator` |
| 5, A4 StartUp version | one range | `o.ManagerVersionAttempts = profile.StartUpVersionAttempts` |
| 13, 14 translators test the vendor | `ctx.Vendor == DieboldNixdorf` | `TranslationContext.Capabilities` from the profile (A8 done) |
| 16 duplicate token lists | second copy | `VendorProfile.DefaultProfiles` built from the shared profiles (A6 done) |
| 18 host probe | System32 only | `AddAtm360HostMonitor(..., xfsEnvironment.DllPath)` |
| 7 registry roots | 4 fixed | `XfsPlatformOptions.RegistrySearchRoots`, read by `XfsRegistryCatalog` (M3 done) |
| 19, A10 logical names | typed by hand | `XfsLogicalNameAudit` warns at start when a configured name is not in the registry (warn only) |
| message window kind | n/a | `new Win32MessagePump(messageOnly: !profile.Capabilities.EventWindowTopLevel)` |

The status line at the top of `05-MIGRATION-REVIEW.md` still says A10 and M3 are not done; this review supersedes it (M3 shipped, A10 is half done: warning yes, discovery-assisted configuration no).

## Remaining items

Effort is engineering days including tests. Each is small; none changes the architecture.

| ID | Project | File | Class | Change | Reason | Effort |
|---|---|---|---|---|---|---|
| R1 | XFS.Native | `NativeMethods.cs` | `NativeMethods.Library` | none; keep `"msxfs.dll"` | The library is resolved through `XfsLibraryResolver` with the discovered full path. Accepted. | 0 |
| R2 | XFS.Core | `XfsOptions.cs` | `XfsOptions.ManagerVersions`, `EventMessages` | none; keep defaults | Defaults apply only when the platform is not registered; the Agent always overrides them. Accepted. | 0 |
| R3 | ATM.Agent.HostMonitor | `StandardProbes.cs` | `XfsManagerProbe` | When the DLL is missing, include the searched locations (from `XfsEnvironment.Searched`) in the probe result instead of only the System32 fallback path | A "missing" report that names one folder sends the engineer to the wrong place. | 0.5 |
| R4 | ATM.Devices.Vendors | `Factories.cs` | `XfsDeviceFactory.CreateAsync` | When the machine profile is a known vendor and `Detect` on the session text returns a different vendor, log a warning with both | Today the machine profile silently wins; a mixed or misdetected machine should be visible. | 0.5 |
| R5 | ATM360.Agent / ATM.Agent.Hosting | `Composition.cs`, new command in `AgentProgram` | `AgentProgram` | Add `--discover-devices`: print logical services found by `XfsRegistryCatalog` with their class and a ready `Monitoring:Devices` JSON snippet. Do not auto-apply. | Finishes A10: engineers stop typing the 13 DN200V logical names by hand. | 1.5 |
| R6 | ATM.Agent.Tests | new `CompositionWiringTests.cs` | n/a | Build the service provider with a fake `IXfsEnvironmentDiscovery` returning a DN profile and assert `XfsOptions.EventMessages`, `ManagerVersionAttempts`, `NativeOptions.LibraryPath` and the pump window kind; repeat for a Generic profile | There is no test today that proves the Agent wiring itself; the pieces are tested, the composition is not. | 1.0 |
| R7 | docs | `05-MIGRATION-REVIEW.md`, `04-HARDCODED-ASSUMPTION-AUDIT.md` | n/a | Update statuses to match this review | Stale status lines mislead. | 0.25 |

Total about 3.75 days. R6 should come first because it protects everything else. R5 is the only item that adds user-visible behaviour.

## Out of scope on purpose

Service names in Remote Operations (`ATM360.ServiceManagement` `ServiceMap`, `Atm360Worker`) and vendor enums in Fleet and Api are other products' configuration, covered by their own guides. They are not part of M5.

## Test plan

Unit (no Windows needed): R6 wiring tests, R3 probe result with a fake `IHostEnvironment`, R4 factory warning with fake adapters.
Integration (Windows lab, DN200V): the three checks from `05-MIGRATION-REVIEW.md` still apply, run with the Agent and compared with the Explorer: 11 of 11 services open, safe door events received, card reader polled. Run R5 on the DN200V and compare the printed names with the Explorer report.
No result of those lab runs is claimed here.

## Not verified

- Nothing in this document was compiled or executed.
- Whether `msxfs.dll` also exists in System32 on the DN image was not checked (still open from the original audit).
- NCR, Hyosung, GRG and OKI profiles have no field evidence; see `MULTI-VENDOR-READINESS.md` (later PR).

## Update: R5 implemented

`ATM360.Agent.exe --discover-devices` (`ATM.Agent.Hosting/DeviceDiscovery.cs`, `DeviceDiscoveryReport`) prints the logical services found by `XfsRegistryCatalog` and a `Monitoring:Devices` snippet. It changes nothing. The DeviceClass is mapped from the XFS class text (IDC, CDM, PTR, PIN, SIU); other classes are listed but not offered. Not compiled, not run on Windows. R3, R4, R6, R7 remain open; note R6: `XfsPlatformCompositionTests` already tests option binding, so the open part is only the profile-to-`XfsOptions`/pump wiring.
