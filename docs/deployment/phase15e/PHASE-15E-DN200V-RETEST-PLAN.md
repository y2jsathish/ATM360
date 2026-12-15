# Phase 15E DN200V retest plan

Passive. No transaction is required. A test deposit only with the lab engineer's approval; record type, time, before and after counters, events and ATM360 status changes, and no PAN, PIN, track data or account data.

## Install and baseline
1. Back up logs, journal, heartbeat and `appsettings.Local.json`. Keep `ATM360-agent-0.3.0` and its checksum; do not overwrite it.
2. Verify the SHA256 of the new MSI, then upgrade with `Install-Atm360AgentOnly.ps1` (preflight and rollback as before).
3. Database: if the server database existed before Phase 15E, run `db/30_CashAcceptor_DeviceClass.sql` once, and deploy the new API build. Without row 8 the server refuses a CashAcceptor device.
4. Heartbeat: 5 devices, 5 connected, 0 unreachable, `FailedDevices = 0`, `Xfs.Started = true`, no repeated InvalidCategory, no journal failures.

## What this version can show
5. CDM units still read (compare each unit with the DN native tool: number, currency, face value, count, status).
6. Open and close the safe door: events journaled; CIM service events appear as `Unknown` with raw id and payload (expected, see the event doc).
7. After any approved test deposit or dispense: a `CashUnitChanged` event for each CDM unit whose count moved, with `observed_delta` and `cause = Undetermined`. A deposit may not change any CDM unit; absence of a CDM event is not a failure.
8. Run `CashReconciler` offline on the before and after counts and attach the report.
9. Stability observation (30 minutes minimum): no uncontrolled retries, failed XFS calls stay 0, journal growth reasonable, CPU and memory recorded by the lab engineer.

## What this version cannot show (do not test, do not claim)
CIM cash-unit inventory, CIM denomination counts, CIM thresholds, CIM reject/retract counters, decoded CIM events.

## To unblock the CIM cash-unit work, capture and send
- the DN XFS CIM header, or
- an XFS Explorer or Test Tool trace of the DN native CIM cash-unit query with the **full** raw buffer (not truncated at 1 KB or 4 KB), plus the same moment's DN native screen showing the CIM unit list.

## Evidence to keep
Heartbeat, Agent log, `CashUnitChanged` events from the journal, DN native screenshots, the reconciliation report.

## Acceptance (hardware evidence required for each)
Five devices connected; no InvalidCategory; CDM unit values equal the DN tool; counter changes explained or explicitly Undetermined; no ATM application interference; no uncontrolled retries; no journal failures. **Nothing is passed until the lab provides this evidence.**
