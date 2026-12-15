# CIM regression tests

All automated tests use fake XFS responses. They prove selection, translation and recovery **logic**. They do not prove DN compatibility.

| Id | Test | Where | Run result |
|---|---|---|---|
| CIM-001 | acceptor sends only category 1301, never 301/303 | `tests/ATM.Devices.Tests/CimTests.cs` | passed (Linux, .NET 10) |
| CIM-002 | CIM status structure decoded (state, door, acceptor, raw code) | same | passed |
| CIM-003 | service class per device class | same, `AdapterTests.cs` | passed |
| CIM-004 | dispenser still reads 301 then 303 | `CimTests.cs` + the existing CDM tests | passed |
| CIM-005 | recycler: CIM half rejects category -> acceptor not reported, dispenser fine; working CIM half reports both; every vendor builds `ICashAcceptor` | `CimTests.cs`, `AdapterTests.cs` | passed |
| CIM-006 | InvalidCategory/UnsupportedCategory classified `Unsupported`; supervisor keeps the session, creates the device once, does not repeat the query in a loop | `CimRecoveryTests.cs`, `ServiceTests.cs` | passed |
| CIM-007 | ConnectionLost stays a bounded retry that escalates to a rebuild (existing supervisor behaviour, classification pinned) | `CimRecoveryTests.cs`, existing `ServiceTests` | passed |
| CIM-008 | unknown or unmapped acceptor code stays Unknown, never Ok | `CimTests.cs` | passed |
| CIM-009 | cash-unit pointer parsing | **not implemented** (structure unavailable) | not tested |
| CIM-010 | null native buffer rejected. A truncated structure cannot be detected: an XFS result buffer carries no length, so the first version of this test read past the allocation and crashed the test host on CI; it was removed, not skipped. | `CimTests.cs` | passed |
| CIM-011 | CIM event decoding | **not implemented** (ids unavailable) | not tested |
| CIM-012 | 4 reading + 1 failed CIM: Partial, Degraded, exact reason; 5 reading: Operational | `InstallerContractTests.cs` | passed |
| CIM-013 | five-device DN200V configuration accepted by the Agent's own validator | `InstallerContractTests.cs`, offline installer tests | passed |
| CIM-014 | LocalSystem service start | `agent-msi` job on a Windows runner (existing installer tests) | see release notes for the CI run |
| CIM-015 | restart and session cleanup | existing Agent host and XFS manager tests; Windows service stop/start in the `agent-msi` job | see release notes for the CI run |

Whole solution on Linux: every test project passed (Agent 183, Devices 170, Monitoring 127, XFS.Core 84, XFS.Platform 34, others unchanged). Installer offline tests under pwsh 7: all passed.
