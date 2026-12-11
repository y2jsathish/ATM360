# .NET platform decision: stay on .NET 10 or return to .NET 8 LTS (Workstream 5)

Date: 2026-12-11. **Decision: stay on .NET 10. Do not move to .NET 8.** Lifecycle facts below were read from Microsoft's pages on 2026-12-11, not from memory. Nothing was compiled or run; the repository analysis is by reading source.

## Support lifecycle comparison

| Version | Released | Type | End of support | Left from 2026-12-11 |
|---|---|---|---|---|
| .NET 8 | 2023-11-14 | LTS | **2026-11-10** | **already out of support (about 1 month ago)** |
| .NET 9 | 2024-11-12 | STS (24 months) | 2026-11-10 | already out of support |
| .NET 10 | 2025-11-11 | **LTS (3 years)** | **2028-11-14** | about 23 months |
| .NET 11 | 2026-11-10 | STS (24 months) | 2028-11-14 | not a candidate: short-lived release for a bank estate |

Sources: [.NET and .NET Core Support Policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) (dates, LTS three years, STS two years) and the Microsoft .NET blog post on .NET 8 and 9 end of support ([devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/)), which says that after 2026-11-10 there are no security fixes or technical support for either, that apps keep running, and that .NET 10 is LTS through November 2028. The pages give the .NET 10 end date as November 14, 2028 (table) and "November 2028" (blog). **The question "remain on 10 or downgrade to 8 LTS" has an answer from the calendar alone: .NET 8 is no longer an LTS anyone supports.** A downgrade would move a bank-facing product from a supported runtime to an unsupported one.

## Compatibility analysis (from this repository)

| Area | Finding | Effect of moving to .NET 8 |
|---|---|---|
| Target framework | `Directory.Build.props` sets `net10.0` for all 83 projects; two WPF projects override it (`ATM360.Dashboard`, `ATM360.XfsExplorer.UI`: `net10.0-windows`) | Three places to edit, but see the rows below |
| Package pins | `Directory.Packages.props` pins Microsoft.Extensions.*, ASP.NET Core, EF Core, Sqlite, EventLog, Pkcs, `Microsoft.Bcl.Cryptography` at 10.0.x | Every one would have to go back to 8.0.x; some packages used here have no 8.x line with the same API |
| Built-in OpenAPI | `Program.cs` uses `AddOpenApi` and `MapOpenApi` (`Microsoft.AspNetCore.OpenApi`, built in from .NET 9) | **Not available in .NET 8.** Needs Swashbuckle or NSwag; the committed `docs/api/openapi.v1.json` snapshot and its contract test would be regenerated and the published contract would change |
| .NET 9+ APIs | `Ingestion.cs` calls `Guid.CreateVersion7()` (.NET 9) | Compile error on .NET 8: replace and re-check ordering assumptions of event ids |
| Language | `LangVersion=latest` with `TreatWarningsAsErrors`; the .NET 8 SDK ships C# 12 | Any C# 13 or 14 feature in 83 projects fails to compile; a full compile is the only way to find them |
| Analyzers | `AnalysisLevel=latest`, warnings are errors | A different SDK brings different analyzer rules, so new warnings become errors |
| Agent runtime | The Agent publishes `win-x86 --self-contained`, so the ATM needs no installed runtime | No ATM image dependency on either version |
| OS floor | Microsoft's supported-OS pages for .NET 8 and .NET 10 list the same oldest client entry, Windows 10 1607 (E), and Server 2012 and later; neither mentions Windows 7 or 8.1 (the pages are internally inconsistent about the "(E)" suffix) | **No difference between the two.** ATMs still on Windows 7 or 8.1 cannot run either; that is a separate question for the vendor matrix |
| Server | IIS with the ASP.NET Core Hosting Bundle (`SERVER-PACKAGE.md`) | Hosting Bundle 10 installs side by side with 8; no benefit |
| CI and installers | `ci.yml`, `release.yml`, `azure-pipelines.yml` request `10.0.x`; installers publish self-contained | Pipeline and prerequisite lists would change |

## Risk assessment

| Option | Risk | Level |
|---|---|---|
| Stay on .NET 10 | Newer runtime has had less field time in banks; mitigated by self-contained Agent deployment (the runtime is under your control, not the ATM image's) and by monthly servicing: patches are already pinned at 10.0.16 | Low |
| Move to .NET 8 | Unsupported runtime from day one, no security fixes; public OpenAPI contract changes; hidden compile errors across 83 projects; two CI cycles of rework | **High** |
| Move to .NET 11 | STS: support ends 2028-11-14, the same day as .NET 10 even though it is newer; adds change for no longer support window | Medium, no benefit |

## Migration effort

| Path | Effort (days) | Notes |
|---|---|---|
| Stay on .NET 10 | 0.5 | Add `global.json` (SDK 10, `rollForward: latestFeature`) so builds are reproducible; keep patches current monthly |
| Downgrade to .NET 8 | 8 to 12 | TFM and 40-odd package pins, replace built-in OpenAPI and regenerate the contract and its tests, replace `CreateVersion7`, find C# 13/14 uses by compiling, new analyzer warnings, pipelines, installers, re-run every test. **Not recommended, and it would still end in unsupported software** |
| Plan the next LTS move | 3 to 5 in 2028 | .NET releases follow a yearly cadence with even-numbered releases as LTS (stated by the support policy page), so the next LTS after .NET 10 should be .NET 12 in November 2027; confirm on the policy page then. Move during 2028 H1, before 2028-11-14 |

## Decision matrix

Scores 1 (poor) to 5 (good). Weights reflect a bank estate: support and security first.

| Criterion | Weight | .NET 8 | .NET 10 | .NET 11 |
|---|---|---|---|---|
| Security fixes available today | 5 | 1 | 5 | 5 |
| Remaining support window | 4 | 1 | 4 | 3 |
| Rework for this repository | 4 | 1 | 5 | 4 |
| Fit with built-in OpenAPI and current code | 3 | 1 | 5 | 5 |
| ATM OS compatibility (same floor) | 3 | 3 | 3 | 3 |
| Field maturity | 2 | 5 | 3 | 1 |
| **Weighted total (out of 105)** | | **35** | **91** | **79** |

Calculation: .NET 8 = 5·1 + 4·1 + 4·1 + 3·1 + 3·3 + 2·5 = 35. .NET 10 = 25 + 16 + 20 + 15 + 9 + 6 = 91. .NET 11 = 25 + 12 + 16 + 15 + 9 + 2 = 79. The ranking is unchanged and is not close.

## Recommendation

1. **Remain on .NET 10 (LTS to 2028-11-14).**
2. Add `global.json`, and pin the SDK in the three pipelines to one band (`10.0.x` already).
3. Keep the Agent self-contained and review the .NET 10 patch level monthly; the dashboard, Explorer and server follow the same patch.
4. Put a calendar item for 2028 H1 to move to the next LTS.
5. Separately resolve which Windows versions the ATM fleet runs: if any ATM is older than Windows 10 1607, neither .NET 8 nor .NET 10 supports it, and a .NET Framework 4.8 agent would be a different project. That is a question for the estate owner and is tracked in `MULTI-VENDOR-READINESS.md`.

## Not verified

- The supported-OS pages could not be read as authoritative on the "(E)" and "(IoT)" suffixes; do not treat the Windows 10 1607 floor as certain for your ATM images. Test the self-contained Agent on each image.
- No build was run on either SDK. The list of .NET 9+ API uses was found by search for a few known APIs, not by compiling, so the downgrade effort is an estimate.
