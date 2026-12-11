# Hardcoded vendor and environment assumption audit (Rule 3)

Method: grep of production source for `msxfs`, `ProBase`, `WOW6432`, `SOFTWARE\XFS`, `VendorType.<vendor>`, vendor names, version words and message numbers, then each hit read in context. Tests and Fleet/Remote Operations excluded. Status after Phase 15D is in the last column.

| # | Project | File | Class.Method | Hardcoded value | Risk | Recommendation | Status |
|---|---|---|---|---|---|---|---|
| 1 | XfsExplorer.Diagnostics | `XfsManagerLocator.cs` | `Find` | `C:\ProBase\bin\msxfs.dll`, order SysWOW64, System32, ProBase | Medium: order differed from #2 | shared search order, DN path as default config | **fixed** |
| 2 | XfsExplorer.Diagnostics | `EnvironmentDiscovery.cs` | `EnvironmentDiscoveryOptions.XfsDllCandidates` | different order, same ProBase path | Medium | removed | **fixed** |
| 3 | XfsExplorer.Diagnostics | `EnvironmentDiscovery.cs` | `VendorDetector.Rules` | token lists for 5 vendors, first match wins, `oki` substring | High: silent wrong vendor | profile tokens, ambiguity gives Generic, short tokens stand alone | **fixed** |
| 4 | XfsExplorer.Diagnostics | `ExplorerSession.cs` | `CaptureEnvironment` | `DetectedVendor.Contains("Diebold")` selects DN translators | High: only DN could be selected | `Profile.Vendor` | **fixed** |
| 5 | XfsExplorer.XFS | `ExplorerXfsHost.cs` | `VersionAttempts`, `IsVersionError` | 4 version encodings, error list | Medium: not shared | `XfsVersionNegotiator` + profile attempts | **fixed** |
| 6 | XfsExplorer.XFS | `ExplorerXfsHost.cs` | ctor | `EventMessages = DieboldNixdorfObserved` for every machine | High on NCR etc: events arrive on other numbers | take from profile (needs discovery before manager start) | open (E1, 1 day) |
| 7 | XfsExplorer.Diagnostics | `XfsRegistryScanner.cs` | `XfsRoot`, `XfsRootWow`, `Scan` | 4 fixed roots | Medium: `WOW6432Node` ok, `WOSA/XFS_ROOT` not searched | read `Xfs:RegistrySearchRoots` (M3) | open |
| 8 | XfsExplorer.Diagnostics | `Certification/DnProBase.cs` | `DnProBaseOptions` | ProTopas and ProBase version keys | Low: marked candidates | keep; move to DN lab profile data | accepted |
| 9 | XFS.Core | `XfsOptions.cs` | `ManagerVersions`, `EventMessages` | 2.0 to 3.50; Documented +8..+11 | **High for Agent on DN**: events are never received | Agent takes both from the profile (M5) | open, needs go-ahead |
| 10 | XFS.Native | `NativeMethods.cs` | `Library` | `"msxfs.dll"` | Low | resolved through `XfsLibraryResolver` | accepted |
| 11 | XFS.Native | `XfsLibraryResolver.cs` | `Configure`, `_overridePath` | single override else OS search; no ProBase | **High on DN**: msxfs.dll is under `C:\ProBase\bin` on the DN200V; the Agent finds it only if `Xfs:LibraryPath` is set or that folder is on PATH (whether System32 also holds a copy on that image was not checked) | feed discovery result into `Configure` (M5) | open, needs go-ahead |
| 12 | XFS.Contracts | `XfsVersion.cs` | `XfsVersionRange.ToDword` | default words unswapped | **High on DN**: WFSOpen -47 | profile `OpenVersionAttempts` through negotiator (M5) | open, needs go-ahead |
| 13 | ATM.Devices.Xfs | `Translators.cs` | `CardReaderTranslator` (line 63) | `ctx.Vendor == DieboldNixdorf` | Medium: vendor test in translator | capability rule | open (M8) |
| 14 | ATM.Devices.Xfs | `Translators.cs` | SIU translator (line 499) | DN branch: aux tamper word is `Other` | Medium | `SiuAuxTamperIsReliable` | open (M8) |
| 15 | ATM.Devices.Xfs | `StatusMapping.cs` | DN card reader override (line 164) | media word 2 is Present, retain bin 2 is NotSupported | Low: field verified | keep, key on profile | accepted |
| 16 | ATM.Devices.Vendors | `VendorProfile.cs` | `DefaultProfiles` | token lists: DN `Diebold, Nixdorf, Wincor` (no `probase`, `dn_`), others | Medium: **second copy**, differs from #3 | build from `XfsVendorProfiles` (M4) | open, needs go-ahead |
| 17 | ATM.Devices.Vendors | `Factories.cs` | `VendorAdapterFactory.Detect` | per session, from SPI and service version text; no match or several gives Generic | Medium: third detection path | detect once per machine through profile, per session only to confirm | open |
| 18 | ATM.Agent.HostMonitor | `StandardProbes.cs` line 182, `Options.cs` line 70 | XFS manager probe | `System32\msxfs.dll` default | **High on DN**: probe looks only in System32 (or `XfsManagerPath`), so it can report the manager missing when the DLL is under ProBase\bin | use `IXfsEnvironmentDiscovery` | open, needs go-ahead |
| 19 | ATM360.Agent | `appsettings.json` | `Monitoring:Devices[].LogicalName` | logical names typed by hand, validated non-empty (`ConfigurationValidator.cs:118`) | Medium: DN200V has 13 names in `HKU\.DEFAULT\XFS`; typos give -43 | offer discovered names, warn on unknown | open |
| 20 | ATM360.VendorCertification | `Model.cs` | `Vendors.Folder/Display` | vendor switch | Low | needed for lab layout; derive from profiles later | accepted |
| 21 | ATM360.XfsSimulator | `Fleet.cs` | vendor counts | per-vendor fleet | Low | profile-driven event numbers (M7) | accepted |
| 22 | Fleet, RemoteOperations, Api | various `Vendor` enums and maps | vendor names | n/a | out of scope | not modified | n/a |

Summary: 22 findings, 5 fixed, 6 High or worse open, all of them in the Agent path (rows 9, 11, 12, 16 to 18). The DN200V proves rows 9 and 12 are real faults, not style: with default settings the Agent would get -47 on WFSOpen and would receive no DN events. Row 11 depends on how the DLL is installed on each image.
