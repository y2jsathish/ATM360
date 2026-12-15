# CIM root cause analysis (DN200V, `DN_CimRm4V`, `WFSGetInfo` InvalidCategory -19)

Status: root cause established **from the source code and the field log**. Not reproduced on a DN200V. The fix is verified by fake-XFS tests only.

## Path that failed

| Step | File | Class.Method | What happens |
|---|---|---|---|
| 1 | field config | `Monitoring:Devices` | `DN200V-CIM`: `DeviceClass=CashRecycler`, `LogicalName=DN_CimRm4V` |
| 2 | `src/Devices/ATM.Devices.Vendors/Factories.cs` | `XfsDeviceFactory.PrimaryClass` | `CashDispenser or CashRecycler => XfsServiceClass.Cdm`. The business class decides the XFS class. |
| 3 | same | `XfsDeviceFactory.CreateAsync` | opens the **primary** `LogicalName` as class `Cdm`. The session is labelled "Cdm", which is why the log said `class "Cdm"` for `DN_CimRm4V`. |
| 4 | `src/Devices/ATM.Devices.Xfs/XfsDevices.cs` | `XfsCashRecycler.ReadStatusAsync` -> `CdmReader.ReadAsync` | sends `XfsCategories.Status(Cdm)` = **301** on that session. The CIM half only runs when `CashInLogicalName` is set, which the field config did not do. |
| 5 | `src/Xfs/XFS.Core/XfsSession.cs` | `GetInfoAsync` | `WFSGetInfo` category 301 on a CIM service -> `InvalidCategory (-19)`. |
| 6 | `src/Xfs/XFS.Core/XfsErrorTranslator.cs` | `Classify` | -19 -> `XfsErrorKind.Protocol` -> `XfsProtocolException`. |
| 7 | `src/Monitoring/ATM.Monitoring.Core/Recovery.cs` | `RecoveryClassifier.Classify` | `XfsProtocolException => Retry`. |
| 8 | `.../DeviceSupervisor.cs` | `RunAsync` | `Retry` + 3 failures (`FailuresBeforeRecovery`) => recreate: close the session, back off, open a new one, send 301 again. Repeats; after `UnreachableAfterRecoveryFailures` the device is Unreachable and Health goes Degraded. |

## Answers to the questions in the brief

- **A. Why does `XfsCashRecycler` call `CdmReader`?** A recycler is modelled as CDM (dispense) plus an optional CIM half. The CDM half is mandatory and always read first.
- **B. Is CashRecycler wrongly mapped to CDM?** It is mapped to CDM by design, and that is right for a CDM service that also accepts. It is wrong for a standalone CIM service, and the model had no way to say "this logical name is CIM only". That is the defect.
- **C. Correct service-class requirements?** No: `DN_CimRm4V` was opened as `Cdm`.
- **D. Which category was sent?** 301 (CDM status), derived by `XfsCategories.Status(serviceClass) = class * 100 + 1`.
- **E. Does the code support CIM structures?** Only the status prefix (`CimTranslator.Translate`: device, safe door, acceptor). Nothing for CIM cash units.
- **F. Is the class chosen from the business `DeviceClass`?** Yes (`PrimaryClass`).
- **G. Does version negotiation matter?** Not for this failure: the open succeeded (service 3.50). The category was wrong, not the version.
- **H. Are vendor capabilities ignored?** No vendor branch is involved. The vendor profile only supplies open-version attempts.

Second defect, same incident: an unsupported category is a configuration fact, not a transient fault. Retrying it and rebuilding the session can never succeed and only inflates the failed-call count.

Third, found while fixing: the `DN-LAB` template shipped by this project (PR 83) listed `DN_CimRm4V` as `CashRecycler`. That template carried the same defect.

## Not established (needs DN evidence)

- That `WFS_INF_CIM_STATUS` is 1301 and the first three fields of the DN CIM status are device, safe door, acceptor. This follows the CEN/XFS 3.x numbering the code already uses, and is marked unverified in `XfsStatusCodes.cs`. The DN200V retest confirms or refutes it.
- The CIM cash-unit information category and structure, and the CIM event ids. No header or vendor document was available, so none was written (see CIM-FIX-IMPLEMENTATION.md).
