# CIM fix: implementation

| Project | File | Class.Method | Defect | Fix | Tests |
|---|---|---|---|---|---|
| ATM.Devices.Abstractions | `Enums.cs` | `DeviceClass` | no way to monitor a CIM service on its own | new `CashAcceptor`, appended last so existing numbers do not move | CIM-003, CIM-013 |
| ATM.Devices.Abstractions | `Status.cs`, `Devices.cs` | `CashAcceptorStatus`, `ICashAcceptor` | no status type | new status (state, acceptor, safe door, `CashUnitsReported`=false) and interface | CIM-002 |
| ATM.Devices.Xfs | `XfsDevices.cs` | `XfsCashAcceptor.ReadStatusAsync` | CDM category sent to a CIM service | reads only `Status(Cim)`; never 301 or 303 | CIM-001 |
| ATM.Devices.Xfs | `Translators.cs` | `CimTranslator.TranslateStatus` | no standalone CIM translation | reuses the existing CIM status decode, keeps the raw device code and vendor extras | CIM-002, 008, 010 |
| ATM.Devices.Xfs | `XfsDevices.cs` | `XfsCashRecycler.ReadStatusAsync` | a CIM half that rejects the category failed the whole recycler | InvalidCategory/UnsupportedCategory on the CIM half gives `AcceptorReported=false`, acceptor Unknown; the dispenser side still reports | CIM-005 |
| ATM.Devices.Vendors | `Factories.cs`, `Adapters.cs` | `XfsDeviceFactory.PrimaryClass`, `VendorAdapterBase.Build` | service class chosen only from the business class | `CashAcceptor` => `Cim`; adapter builds `XfsCashAcceptor` for every vendor. No vendor branch in the monitoring engine | CIM-003, 005 |
| ATM.Monitoring.Core | `Recovery.cs` | `RecoveryClassifier.Classify` | InvalidCategory classified `Retry` | new `RecoveryAction.Unsupported` for InvalidCategory and UnsupportedCategory | CIM-006, 007 |
| ATM.Monitoring.Core | `DeviceSupervisor.cs` | `RunAsync` | retry then rebuild session in a loop | `Unsupported`: keep the session, report `Misconfigured` with an actionable reason, retry only every `MisconfiguredRetryInterval` (5 min default), log at Error once per distinct message | CIM-006 |
| ATM.Agent.Hosting | `Status.cs`, `Health.cs` | `AgentDiagnostics.FailedDeviceReasons`, `DevicesHealthCheck` | the exact failure reason was not in the heartbeat or the health text | per-device reason added to both | CIM-012 |
| ATM.Agent.Hosting | `DeviceDiscovery.cs` | `ClassFor` | `--discover-devices` hid CIM services | CIM offered as `CashAcceptor` | CIM-013 |
| deploy | `config/appsettings.DN-LAB.json`, `_AtmCommon.ps1`, installer docs | template and class list | template listed the CIM as `CashRecycler` | `CashAcceptor`; installer validates through the Agent itself | offline installer tests |

## Deliberately not implemented

- **CIM cash units and cash counts.** The category number and structure were not available, and the brief forbids guessing. `CashUnitsReported` is always false and no count is ever inferred. Needs the DN `XFSCIM.H` and the DN native tool output.
- **CIM event decoding.** No CIM event ids were verified, so no `CimEventDecoder` was added. CIM events are still journalled with their raw id, class, service and timestamp through the generic path, and status transitions come from polling. Class decoders are opt-in in any case.
- **Registry-based class check at open.** An automatic comparison of `DeviceClass` with the registry class text of the logical service is a worthwhile follow-up; not done to keep this change small.

## Read-only guarantee

No `WFSExecute` was added. The new device uses only `WFSGetInfo`, over the existing session code.
