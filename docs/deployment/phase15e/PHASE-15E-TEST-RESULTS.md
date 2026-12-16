# Phase 15E test results (0.5.0)

Filled in from actual runs on Linux (.NET 10). Hardware validation: none. DN200V evidence used: the recorded Stage A 1.2.1 native graph (52 exact-size blocks at their 32-bit addresses) and the operator's Stage B confirmation of logical units 5, 8, 9, 10.

| Id | Test | Location | Result |
|---|---|---|---|
| CIM-CASH-001 | read CIM cash-unit information (1303), status first | `CimDeviceTests` | pass |
| CIM-CASH-002/003 | parse multiple units, nested physical units, note list | `CimCashUnitReaderTests` (ten real DN units) | pass |
| CIM-CASH-004 | missing or unsupported fields stay null | `CimCashUnitReaderTests` (units 1, 2, 3, 4, 6, 7), `CashUnitModelTests` | pass |
| CIM-CASH-005/006 | null, unreadable, truncated, oversized structures | `CimCashUnitReaderTests` (probe, limits, range check) | pass |
| CIM-CASH-007/008 | count increase and decrease | `CimDeviceTests` (CIM), `CashUnitModelTests`, `ModelTests` (event) | pass |
| CIM-CASH-009 | replacement and reconfiguration | `CimDeviceTests`, `ModelTests` | pass |
| CIM-CASH-010 | counter reset: no invented cause | `CashUnitModelTests` | pass |
| CIM-CASH-011 | CIM event decoding | `CimEventTests` | pass |
| CIM-CASH-012 | unknown events preserved with raw id and facts | `CimEventTests` | pass |
| CIM-CASH-013 | duplicate snapshots give no change | `CimDeviceTests` | pass |
| CIM-CASH-014 | journal replay | existing journal tests (same path) | existing |
| CIM-CASH-015 | server ingestion | not changed in 0.5.0 | not applicable |
| CIM-CASH-016 | dashboard mapping | not implemented | not tested |
| CIM-CASH-017 | CDM and five-device regression | existing Devices, Agent, Monitoring, EventProcessing suites; recycler CIM half asked for status only | pass |
| CIM-CASH-018 | multi-vendor | `CashUnitModelTests`, adapter tests; no vendor branch in the CIM reader | pass |
| CIM-CASH-019 | no Execute | `CimReadOnlyTests` source scan, fake session throws on execute | pass |
| CIM-CASH-020 | health accuracy | existing health tests, unchanged | pass |
| CIM-DN-001 | confirmed units 5, 8, 9, 10 match the DN diagnostics field by field | `CimCashUnitReaderTests` | pass |
| CIM-DN-002 | logical versus physical ids (69736 repeats across 2, 5, 6, 7) | `CimCashUnitReaderTests` | pass |
| CIM-DN-003 | unit 5 note list sums to the confirmed 57 | `CimCashUnitReaderTests` | pass |
| CIM-DN-004 | never all ten verified; only matching operator confirmations verify | `CimCashUnitReaderTests` | pass |
| CIM-DN-005 | unexplained 3240-byte 1318 payload kept raw | `CimEventTests` | pass |

## Run results
Whole solution, local: no failures. Devices 229, EventProcessing 94, Agent 185, Monitoring 128, XFS.Core 84, XFS.Platform 34, XfsExplorer 155 unit and 17 integration. Skipped tests are the existing database-dependent ones. The Windows MSI job (build, install, upgrade to 0.5.0, downgrade refusal, uninstall) runs in CI; its result is on the pull request.
