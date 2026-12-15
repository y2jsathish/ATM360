# ATM360 Agent 0.5.0 release notes (Phase 15E, CIM cash units and events)

Version rule: CI builds `0.5.0-ci.<run number>`. It is newer than 0.4.0, so it upgrades it; 0.4.0 and 0.3.0 are untouched.

## Changed
- New shared XFS platform assembly `XFS.Cim`: a read-only decoder for WFS_INF_CIM_CASH_UNIT_INFO (1303) and WFS_INF_CIM_BANKNOTE_TYPES (1306), bounded by a memory probe, with CIM event decoders. See `PHASE-15E-AGENT-CIM-INTEGRATION.md`.
- The cash acceptor (CIM) device now reports its logical cash units: logical number, separate physical unit id, type, status, currency, denomination and note count where the specification says they are meaningful, otherwise null, plus note-type counters, physical units, raw fields and diagnostics.
- Snapshot comparison for CIM units (count, note type, status, physical unit, reconfiguration, inserted, removed). `CashUnitChanged` events gain `logical_number`, `physical_unit_id` and `note_id`.
- CIM events 1301, 1302, 1303, 1304 and 1308 are decoded; 1318 and every other CIM id keep their raw id and unknown payload facts.
- New configuration (all optional): `Xfs:Cim:ReadCashUnits`, `Xfs:Cim:ReadNoteTypes`, `Xfs:Cim:ConfirmedUnits`, `Xfs:Events:CimDecoders`.
- Server and database: unchanged since 0.4.0. Fleet Management and Remote Operations: untouched.

## Verification state
Logical units 5, 8, 9 and 10 were confirmed by the operator against the DN diagnostics and are the DN200V regression fixtures. Logical units 1, 2, 3, 4, 6 and 7 are decoded and structurally consistent only. **Not all ten units are certified.** The Agent marks a unit Verified only when an operator entry in `Xfs:Cim:ConfirmedUnits` matches.

## Not in this release
Server API endpoints and dashboard views for CIM units, performance measurements, any cash movement command. 1318 stays unverified.

## Status
Tested with the recorded DN200V Stage A native graph and the operator's Stage B confirmation. Not yet run as an Agent on a DN200V.
