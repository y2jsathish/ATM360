# Phase 15E DN200V retest plan

Passive. No transaction is required. A test deposit only with the lab engineer's approval; record type, time, before and after counters, events and ATM360 status changes, and no PAN, PIN, track data or account data.

## Install and baseline
1. Back up logs, journal, heartbeat and `appsettings.Local.json`. Keep the previous MSI (0.4.0, or 0.3.0) and its checksum; do not overwrite it.
2. Verify the SHA256 of the new MSI, then upgrade with `Install-Atm360AgentOnly.ps1` (preflight and rollback as before).
3. Database: if the server database existed before Phase 15E, run `db/30_CashAcceptor_DeviceClass.sql` once, and deploy the new API build. Without row 8 the server refuses a CashAcceptor device.
4. Heartbeat: 5 devices, 5 connected, 0 unreachable, `FailedDevices = 0`, `Xfs.Started = true`, no repeated InvalidCategory, no journal failures.

## What this version can show
5. CDM units still read (compare each unit with the DN native tool: number, currency, face value, count, status).
6. Open and close the safe door: events journaled; CIM service events appear as `Unknown` with raw id and payload (expected, see the event doc).
7. After any approved test deposit or dispense: a `CashUnitChanged` event for each CDM unit whose count moved, with `observed_delta` and `cause = Undetermined`. A deposit may not change any CDM unit; absence of a CDM event is not a failure.
8. Run `CashReconciler` offline on the before and after counts and attach the report.
9. Stability observation (30 minutes minimum): no uncontrolled retries, failed XFS calls stay 0, journal growth reasonable, CPU and memory recorded by the lab engineer.

## What 0.5.0 adds (CIM, read only)
10. Heartbeat still 5 devices connected. The CIM device now reports `CashUnitsReported = true`; no repeated InvalidCategory (a refused 1303 is asked again only after an hour).
11. Compare the ten logical units with the DN native tool, by LOGICAL number: units 5, 8, 9, 10 are the confirmed ones (57 notes; AED 100 x4; AED 500 x4; AED 1000 x0). For units 1, 2, 3, 4, 6, 7 record what the DN shows (count, status; unit 3 SLOT4 recycling and unit 4 HEADUNIT, whose logical and physical status disagree). They stay uncertified until then.
12. Optionally place the four confirmations (`appsettings.cim-confirmed-units.DN200V.example.json`) in `appsettings.Local.json` to see them reported Verified.
13. Open and close the safe door: events 1301 and 1302 appear decoded (`Cim.SafeDoorOpen`, `Cim.SafeDoorClosed`).
14. Controlled deposit or replenishment on a lab ATM only, approved by the lab owner: a 1303 capture before and after, and the `CashUnitChanged` events in between (kind, `logical_number`, `note_id`, delta, cause Undetermined). Record every CIM event id that arrives, in particular 1303, 1304, 1308 and any 1318 with its payload size.

## Still not shown (do not claim)
Certification of units 1, 2, 3, 4, 6, 7; note-id to denomination for unit 5 unless 1306 answers (or the DN screen confirms); server and dashboard CIM views; performance figures.

## Evidence to keep
Heartbeat, Agent log, `CashUnitChanged` events from the journal, DN native screenshots, the 1303 captures before and after, the reconciliation report.

## Acceptance (hardware evidence required for each)
Five devices connected; no InvalidCategory; CDM unit values equal the DN tool; counter changes explained or explicitly Undetermined; no ATM application interference; no uncontrolled retries; no journal failures. **Nothing is passed until the lab provides this evidence.**
