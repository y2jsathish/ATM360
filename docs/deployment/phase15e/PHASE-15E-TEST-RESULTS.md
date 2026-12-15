# Phase 15E test results

Filled in from actual runs. Synthetic data throughout; nothing here proves DN compatibility.

| Id | Test | Location | Result |
|---|---|---|---|
| CIM-CASH-001 | read CIM cash-unit information | not implemented (blocked) | not tested |
| CIM-CASH-002/003 | parse multiple / nested units | not implemented (blocked) | not tested |
| CIM-CASH-004 | missing fields stay null | `CashUnitModelTests` | see run below |
| CIM-CASH-005/006 | null pointers, invalid native structures | not implemented for CIM units (blocked); the existing CDM and CIM-status null-buffer tests run | not tested for cash units |
| CIM-CASH-007/008 | count increase / decrease | `CashUnitModelTests`, `MonitoringSourceTests` | see run below |
| CIM-CASH-009 | replacement | `CashUnitModelTests` | see run below |
| CIM-CASH-010 | counter reset (drop to zero; no invented cause) | `CashUnitModelTests` | see run below |
| CIM-CASH-011 | CIM event decoding | not implemented (blocked); event-triggered refresh tested in `ServiceTests` | decoding not tested |
| CIM-CASH-012 | unknown events preserved | existing decoder tests (`Unknown` payload) | existing, unchanged |
| CIM-CASH-013 | duplicate snapshots | `CashUnitModelTests` (identical snapshots give no change) | see run below |
| CIM-CASH-014 | journal replay | existing journal tests; `CashUnitChanged` uses the same path | not separately tested |
| CIM-CASH-015 | server ingestion | not implemented (no new server endpoint); ref data row and range widened | not tested (SQL tests need a database) |
| CIM-CASH-016 | dashboard mapping | not implemented | not tested |
| CIM-CASH-017 | CDM regression | existing Devices, Agent and Monitoring suites | see run below |
| CIM-CASH-018 | multi-vendor | `CashUnitModelTests` (vendor carried, no vendor branch); adapter tests for every vendor | see run below |
| CIM-CASH-019 | no WFSExecute | the fake XFS session throws on any execute call; every device read test passes | passes by construction |
| CIM-CASH-020 | health accuracy | existing health tests, unchanged | see run below |

## Run results
Local (Linux, .NET 10, pwsh 7), whole solution: no failures. Devices 183, Agent 183, Monitoring 128 (stable over 8 consecutive runs after the first version of the new refresh test was found to depend on a wrong assumption and was rewritten), EventProcessing 92, XFS.Core 84, XFS.Platform 34. Offline installer tests, package tests: passed. Skipped tests are the existing database-dependent ones.
Windows installer job: see the pull request checks; its result is recorded in the release notes when it finishes.
