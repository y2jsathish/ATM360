# Build instructions

## Prerequisites
- .NET 10 SDK (any OS can build and test the libraries; the WPF app builds on Linux and Windows, but only **runs** on Windows).
- Nothing else. NuGet packages restore from nuget.org (Serilog, Microsoft.Data.Sqlite, CommunityToolkit.Mvvm).

## Build and test
```
dotnet build tools/XfsExplorer/ATM360.XfsExplorer.sln -c Release
dotnet test  tools/XfsExplorer/ATM360.XfsExplorer.sln -c Release
```
The solution is also part of `ATM360.sln`. Warnings are errors; the build is clean.

Tests (79 at the time of writing: 74 unit, 5 integration) run against a fake XFS manager. They need no hardware and no Windows.

## Publish for an ATM
The ATM's XFS manager (`msxfs.dll`) and the vendor service providers are 32-bit, and a 64-bit process cannot load them. The UI project therefore targets **x86**:
```
dotnet publish tools/XfsExplorer/src/UI/ATM360.XfsExplorer.UI.csproj -c Release -r win-x86 --self-contained true -o out/XfsExplorer
```
- Self-contained is recommended: ATMs rarely have the .NET 10 runtime. The output is about 136 MB (WPF cannot be trimmed).
- Use `--self-contained false` only if the .NET 10 **x86** Desktop Runtime is installed on the ATM.
- Build in your own pipeline and sign the executable according to your ATM application-control policy. A binary built elsewhere should not be copied onto an ATM without that.

Verified in this repository: the publish command above succeeds on Linux and produces a `PE32 executable (GUI) Intel 80386` with the x86 SQLite native library. **Not verified:** launching it, because that needs Windows.

## Project map
| Project | Purpose |
|---|---|
| `ATM360.XfsExplorer.Core` | Models, read-only policy, audit log |
| `ATM360.XfsExplorer.XFS` | Guarded native API, host over the shared `XFS.*` libraries, bounded raw capture, status reader |
| `ATM360.XfsExplorer.Diagnostics` | Registry scan, discovery, connectivity, events, trace, certification, DN checklist, compatibility, power tools, `ExplorerSession` |
| `ATM360.XfsExplorer.Reporting` | JSON, CSV, Markdown, ZIP exports and the evidence package |
| `ATM360.XfsExplorer.Storage` | SQLite schema, store, retention |
| `ATM360.XfsExplorer.UI` | WPF (MVVM) front end, x86 |
