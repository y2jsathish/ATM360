# ATM360 compatibility report

**No mapping issues found** in what was observed.

## Status: actual response versus the Agent's mapping

| Service | Class | Leading raw words | ATM360 state | Signals | Issue |
| --- | --- | --- | --- | --- | --- |
| DN_BarCodeScanner4 | PTR | 0 3 3 3 3 3 3 3 | Online | (none) |  |
| DN_PtrRcpt | PTR | 0 0 0 3 3 3 3 3 | Online | (none) |  |
| DN_IDCS8700 | IDC | 0 2 2 1 0 6 46960 6160 | Online | (none) |  |
| DN_SecDipCardRdr | IDC | 0 2 2 1 0 5 9912 5559 | Online | (none) |  |
| DN_SecDipCardRdr_SAM1 | IDC | 0 2 2 1 0 3 11552 5559 | Online | (none) |  |
| DN_CdmRm4V | CDM | 0 3 1 0 23008 6161 25792 3728 | Online | (none) |  |
| DN_SystemCtrlInt | SIU | 0 1 0 0 0 0 0 0 | Online | (none) |  |
| DN_CimRm4V | CIM | 0 3 0 0 4 0 0 0 | (not decoded) |  |  |
| DN_CdmRm4V | CDM | 0 2 1 0 46720 6160 24640 3728 | Online | SafeDoorOpen |  |
| DN_SystemCtrlInt | SIU | 0 1 0 0 0 0 0 0 | Online | (none) |  |
| DN_CimRm4V | CIM | 0 2 0 0 4 0 0 0 | (not decoded) |  |  |
| DN_CdmRm4V | CDM | 1 2 1 0 20704 3747 9912 5559 | Offline | SafeDoorOpen |  |
| DN_CimRm4V | CIM | 1 2 0 0 4 0 0 0 | (not decoded) |  |  |
| DN_CdmRm4V | CDM | 0 3 1 0 20944 3747 30784 3728 | Online | (none) |  |
| DN_SystemCtrlInt | SIU | 0 1 0 0 0 0 0 0 | Online | (none) |  |
| DN_CimRm4V | CIM | 0 3 0 0 4 0 0 0 | (not decoded) |  |  |
| DN_SecDipCardRdr | IDC | 0 6 2 1 0 5 21200 6040 | Online | (none) |  |
| DN_SecDipCardRdr_SAM1 | IDC | 0 2 2 1 0 3 19560 6040 | Online | (none) |  |
| DN_SecDipCardRdr | IDC | 0 1 2 1 0 7 22840 6040 | Online | (none) |  |
| DN_SecDipCardRdr_SAM1 | IDC | 0 2 2 1 0 3 22840 6040 | Online | (none) |  |
| DN_SecDipCardRdr | IDC | 0 6 2 1 0 5 19888 6040 | Online | (none) |  |
| DN_SecDipCardRdr_SAM1 | IDC | 0 2 2 1 0 3 22840 6040 | Online | (none) |  |
| DN_SecDipCardRdr | IDC | 0 2 2 1 0 5 21856 6040 | Online | (none) |  |
| DN_SecDipCardRdr_SAM1 | IDC | 0 2 2 1 0 3 23496 6040 | Online | (none) |  |

## Events

| Service | Event | Code | ATM360 kind | Issue |
| --- | --- | --- | --- | --- |
| DN_BarCodeScanner4 | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_PtrRcpt | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_IDCS8700 | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr_SAM1 | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_CdmRm4V | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_SystemCtrlInt | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_CimRm4V | STATUS_BASELINE | 0 | LinkDiagnostic |  |
| DN_CdmRm4V | CDM_SERVICE_EVENT_301 (+1) - seen when the safe door was opened | 301 | ServiceEvent |  |
| DN_CimRm4V | CIM_SERVICE_EVENT_1301 (+1) - seen when the safe door was opened | 1301 | ServiceEvent |  |
| DN_CdmRm4V | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SystemCtrlInt | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_CimRm4V | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_CdmRm4V | CDM_SERVICE_EVENT_319 (+19) | 319 | ServiceEvent |  |
| DN_CimRm4V | CIM_SERVICE_EVENT_1318 (+18) | 1318 | ServiceEvent |  |
| DN_CimRm4V | WFS_SYSE_DEVICE_STATUS | 4 | StatusChanged |  |
| DN_CdmRm4V | WFS_SYSE_DEVICE_STATUS | 4 | StatusChanged |  |
| DN_CdmRm4V | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_CimRm4V | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_CdmRm4V | CDM_SERVICE_EVENT_302 (+2) - seen when the safe door was closed | 302 | ServiceEvent |  |
| DN_CimRm4V | CIM_SERVICE_EVENT_1302 (+2) - seen when the safe door was closed | 1302 | ServiceEvent |  |
| DN_CdmRm4V | CDM_SERVICE_EVENT_319 (+19) | 319 | ServiceEvent |  |
| DN_CimRm4V | CIM_SERVICE_EVENT_1318 (+18) | 1318 | ServiceEvent |  |
| DN_CimRm4V | WFS_SYSE_DEVICE_STATUS | 4 | StatusChanged |  |
| DN_CdmRm4V | WFS_SYSE_DEVICE_STATUS | 4 | StatusChanged |  |
| DN_CdmRm4V | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SystemCtrlInt | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_CimRm4V | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr_SAM1 | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr_SAM1 | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr_SAM1 | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr | STATUS_CHANGE | 0 | LinkDiagnostic |  |
| DN_SecDipCardRdr_SAM1 | STATUS_CHANGE | 0 | LinkDiagnostic |  |

The projection itself (device state to ATM state) is verified by the server test suite. This check only confirms the Agent will hand it usable device facts.
