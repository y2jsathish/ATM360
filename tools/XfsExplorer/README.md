# ATM360 XFS Explorer

Engineering and certification tool. **Not** part of ATM360 production monitoring. Run it on an ATM *before* deploying ATM360.Agent to check that the CEN/XFS environment behaves the way the Agent expects.

## Read-only guarantee

Allowed: `WFSStartUp/CleanUp`, `WFSOpen/Close`, `WFSGetInfo`, `WFSAsyncGetInfo`, `WFSRegister/Deregister`, discovery, status monitoring, diagnostics, reporting.
Prohibited: `WFSExecute` / `WFSAsyncExecute` and therefore cash dispense or retract, card capture or eject, PIN operations, customer transactions, any financial operation.

Enforced by three independent controls, each covered by tests:

1. `ReadOnlyNativeApi` (XFS project) is the only native seam the XFS manager ever receives. It is an allow-list; Execute and AsyncExecute throw `ReadOnlyViolationException` and are audited, and never reach msxfs.dll.
2. The shared XFS framework is configured with `EnableExecute = false` and a deny-all execute policy.
3. A test fails the build if any Explorer source file outside the guard mentions an execute call site.

## Layout

| Project | Role |
|---|---|
| `ATM360.XfsExplorer.Core` | Models, read-only policy, audit log |
| `ATM360.XfsExplorer.XFS` | Guarded native API, host over the shared `XFS.*` libraries, bounded raw capture, status reader |
| `ATM360.XfsExplorer.Diagnostics` | Registry scan, discovery, connectivity, events, trace, certification, DN checklist, compatibility, power tools, `ExplorerSession` |
| `ATM360.XfsExplorer.Storage` | SQLite schema, store, retention |
| `ATM360.XfsExplorer.Reporting` | JSON, CSV, Markdown, ZIP exports; evidence package |
| `ATM360.XfsExplorer.UI` | WPF (MVVM) front end, x86 |

The Explorer reuses the Agent's `XFS.Core`, `XFS.Native` and `ATM.Devices.Xfs` code on purpose: it validates the same native layer the Agent will run.

## Build and test

    dotnet test tools/XfsExplorer/ATM360.XfsExplorer.sln

## What is verified, and what is not

Tests run against a fake XFS manager (real unmanaged WFSRESULT memory, no hardware). Nothing here has run against a real msxfs.dll or a Diebold Nixdorf ProBase machine, and the WPF application has been compiled and published but never launched (it needs Windows). Registry value names other than the CEN/XFS standard ones, and the vendor detection hints, are candidates to confirm on a real machine.

## Guides
[Build](docs/BUILD.md) | [Deployment](docs/DEPLOYMENT-GUIDE.md) | [Operator](docs/OPERATOR-GUIDE.md) | [Troubleshooting](docs/TROUBLESHOOTING.md) | [SQLite schema](docs/SQLITE-SCHEMA.md) | [Screen wireframes](docs/WIREFRAMES.md)


## CIM cash-unit capture (1.1.0)
Read-only capture of the CIM cash-unit information with raw evidence, JSON and certification report and a DN comparison. Native decoding needs a definitions file taken from the DN CIM header; see [docs/CIM-CASH-UNIT-CAPTURE.md](docs/CIM-CASH-UNIT-CAPTURE.md).
