# Agent and Explorer migration review

## Agent

**Status (PR after #55): A1, A2, A3 (event map and top-level event window), A5, A7, A9 and the DN adapter choice are done.** Follow-up PR: A4 done (`XfsOptions.ManagerVersionAttempts`, filled from the profile; `XfsResultCodes.IsVersionError` is the single version-error test), A6 done (`ATM.Devices.Vendors` tokens come from the profiles), the Agent logs the XFS environment and profile at start. Second follow-up: A8 done (`TranslationContext.Capabilities` from the profile; translators no longer test the vendor name) and E1 done (the Explorer takes event numbers and StartUp attempts from the profile discovered at start-up; `ATM360_XFS_EVENTMAP=dn|documented` forces them). Not done: A10, M3.


Checklist of what the Agent hardcodes and what replaces it. Effort is engineering days including tests.

| # | Project | File | Class | Hardcode | Replace with | Reason | Effort | Risk |
|---|---|---|---|---|---|---|---|---|
| A1 | ATM360.Agent | `Program`/host composition | startup | no discovery | `AddXfsPlatform(options)`; log `XfsEnvironment` at start | one discovery for both tools | 0.5 | Low |
| A2 | XFS.Native | `XfsLibraryResolver.cs` | `Configure` | single override | call `Configure(env.DllPath)` and add its folder to PATH (as `App.xaml.cs` does) | ProBase\bin dependencies must resolve | 0.5 | Medium: wrong DLL loaded if two exist; log the path |
| A3 | XFS.Core | `XfsServiceCollectionExtensions.cs`, `XfsOptions.cs` | options | `EventMessages` Documented | `profile.EventMessages` | DN events +20..+23 | 1 | Medium: manager is built before the vendor is known; read profile from discovery before building |
| A4 | XFS.Core | `XfsManager.cs` line 89 | `StartAsync` | one `ManagerVersions` | negotiator over `StartUpVersionAttempts` | StartUp retry | 1 | Low |
| A5 | ATM.Devices.Vendors | `Factories.cs` `XfsDeviceFactory.CreateAsync` | WFSOpen | unswapped words | negotiator over `OpenVersionAttempts` | DN -47 | 1 | Medium: must be tested on a DN machine |
| A6 | ATM.Devices.Vendors | `VendorProfile.cs` | tokens | duplicate list | derive from `XfsVendorProfiles` | no duplicates | 0.5 | Low |
| A7 | ATM.Agent.HostMonitor | `StandardProbes.cs`, `Options.cs` | `XfsManagerProbe` | System32 | `IXfsEnvironmentDiscovery` | false "missing" on DN | 0.5 | Low |
| A8 | ATM.Devices.Xfs | `Translators.cs` | card reader, SIU | `ctx.Vendor == DN` | capability rules | Rule 5 | 2 | Medium: 150 tests must stay green |
| A9 | ATM360.Agent | config validator | `ConfigurationValidator.cs` | none | validate `Xfs` with `XfsPlatformOptionsValidator` | fail early | 0.5 | Low |
| A10 | ATM360.Agent | logical names | `Monitoring:Devices` | typed names | optionally fill from discovered logical services | typos | 1 | Low |

Total about 9 days. Order: A1, A2, A7, A9 (discovery, safe), then A3, A4, A5 (behaviour, test on the DN200V with the Explorer comparing results), then A6, A8, A10. The Agent must pass the same checks on the DN200V that the Explorer passed: 11 of 11 services open, safe door events received, card reader polled.

Risk of doing nothing: rows 9, 11, 12, 18 in the audit. The Agent will not work on a DN machine.

## Explorer

Ownership matrix.

| Concern | Owner after migration | Today | Status |
|---|---|---|---|
| DLL search and vendor evidence | `XFS.Platform` | Explorer + Platform | done |
| Vendor profile and resolution | `XFS.Platform` | Explorer + Platform | done |
| Version negotiation | `XFS.Platform` | Platform (open), StartUp in `XfsManager` | partly |
| Registry scan and models | `XFS.Platform` | Explorer | M3 |
| Event message map | profile | Explorer fixed to DN | E1 |
| Status and event translators | `ATM.Devices.Xfs` | shared already | done |
| Native API, manager, session, events | `XFS.*` | shared already | done |
| Read-only enforcement (`ReadOnlyNativeApi`, deny-all execute) | Explorer | Explorer | stays: it is the safety control of this tool |
| UI, reports (JSON/CSV/MD), certification screens, trace visualisation, diagnostics UX, Watch mode | Explorer | Explorer | stays |
| Certification rules and lab files | `VendorCertification` | partly Explorer (`DnProBaseValidator`) | C1 to C3 |

Refactoring map (project, file, class, reason, effort):

| Item | Project | File | Class | Reason | Effort |
|---|---|---|---|---|---|
| E1 (done) | XfsExplorer.XFS | `ExplorerXfsHost.cs` | ctor | choose event map from discovered profile (create host after discovery, or switch map on a stopped manager) | 1 day |
| M3 | XfsExplorer.Diagnostics to XFS.Platform | `XfsRegistryScanner.cs`, `Registry.cs`, `Files.cs`; models `LogicalServiceInfo`, `ServiceProviderInfo`, `XfsRegistryView`, `DeviceClassId` from `Core/Models.cs` | scanner, reader, probe | shared scan using `RegistrySearchRoots`; one `IFileProbe` instead of adapter | 2 days |
| E2 | XfsExplorer.Diagnostics | `Certification/DnProBase.cs` | `DnProBaseValidator` | becomes a `ICertificationProvider` for DN | 1 day |
| E3 | XfsExplorer.Diagnostics | `EnvironmentDiscovery.cs` | `EnvironmentDiscovery` | keep only machine facts and module list; the rest is `XfsEnvironmentDiscovery` | 1 day |

Behaviour changes already in the Explorer (all tested): DN opens services with swapped words first (one WFSOpen instead of two), vendor detection refuses to guess when two vendors match, the Settings DLL override now reaches discovery.
