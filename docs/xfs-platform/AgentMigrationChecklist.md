# Agent migration checklist (M5)

Status as read from source on `main` on 2026-12-11. "Source" means the code is present; it does not mean it was run on a machine. Evidence column names the place to look.

| # | Item | Source | Lab verified (DN200V) | Evidence / next step |
|---|---|---|---|---|
| 1 | Discovery at start, logged | Done | Not by this review | `Lifecycle.StartAsync` logs DLL, version, profile, evidence |
| 2 | Library path from discovery, folder on PATH | Done | Not by this review | `Composition.AddAtm360Agent` |
| 3 | StartUp version attempts from profile | Done | Not by this review | `o.ManagerVersionAttempts` |
| 4 | WFSOpen version attempts from profile | Done | Not by this review | `XfsDeviceFactory`, `XfsVersionNegotiator` |
| 5 | Event message numbers from profile | Done | Not by this review | `o.EventMessages = profile.EventMessages` |
| 6 | Message window kind from profile | Done | Not by this review | `Win32MessagePump(messageOnly: ...)` |
| 7 | Translators use capabilities, not vendor names | Done | Not by this review | `TranslationContext.Capabilities` |
| 8 | One vendor token list | Done | n/a | `VendorProfile.DefaultProfiles` |
| 9 | Host probe uses discovered DLL | Done | Not by this review | `AddAtm360HostMonitor` |
| 10 | Registry roots configurable | Done | Not by this review | `Xfs:RegistrySearchRoots` |
| 11 | Config validated early | Done | n/a | `ConfigurationValidator`, `XfsPlatformOptionsValidator` |
| 12 | Logical names checked against registry | Warn only | Not by this review | `XfsLogicalNameAudit` |
| 13 | Logical names offered from registry | Done (`--discover-devices`, read-only, Windows) | Not run on a DN200V | `DeviceDiscoveryReport`; unit tests cover the formatting only, not the registry read |
| 14 | Probe reports searched locations | **Open** | n/a | R3 |
| 15 | Machine vs session vendor mismatch logged | **Open** | n/a | R4 |
| 16 | Composition wiring test | **Open** (config binding is tested in `XfsPlatformCompositionTests`; the profile-to-options wiring is not) | n/a | R6 |
| 17 | Agent matches Explorer on DN200V: 11 of 11 open, safe door events, card reader polled | n/a | **Not run** | Lab task |
| 18 | Old status lines updated | **Open** | n/a | R7 |

Sign-off for "M5 closed": rows 13 to 16 and 18 done and row 17 run in the lab with the evidence attached.
