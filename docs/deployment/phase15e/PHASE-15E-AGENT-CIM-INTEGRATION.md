# Phase 15E: CIM cash-unit reader and event decoders in the Agent (version 0.5.0)

Status: **implemented and tested against recorded DN200V evidence. Not yet run on a DN200V by this version.** Logical units 5, 8, 9 and 10 are operator-confirmed against the DN diagnostics. Logical units 1, 2, 3, 4, 6 and 7 are decoded and structurally consistent only and are **not certified**. No claim is made that all ten units are certified.

Baseline: `tools/XfsExplorer/docs/CIM-DN200V-CASH-UNIT-MAPPING-REPORT.md`. Specification: CWA 16926-15:2022 (CEN/XFS 3.50 CIM), read from the official PDF; the layouts also match, byte for byte, the Stage A 1.2.1 capture from the DN200V.

## What changed
| Area | Where | What |
|---|---|---|
| Shared XFS platform | new `src/Xfs/XFS.Cim` | `CimCashUnitDecoder` (WFS_INF_CIM_CASH_UNIT_INFO 1303 and WFS_INF_CIM_BANKNOTE_TYPES 1306), `CimEventDecoder`, `INativeMemory` (VirtualQuery-bounded reads, 32-bit pointer aware). No Execute call exists in this assembly |
| Device layer | `ATM.Devices.Xfs/CimCashUnits.cs`, `XfsDevices.cs` | `CimUnitsReader`, `CimCashUnitMapper`; `XfsCashAcceptor` reads status, then the cash-unit list. A failed or refused cash-unit read leaves the status intact and the units "not reported" |
| Vendor-neutral model | `ATM.Devices.Abstractions` | `CashAcceptorUnit`, `CashAcceptorPhysicalUnit`, `DenominationCounter`; `CashAcceptorStatus.Units`; `CashUnitObservation` gets counters, raw codes, physical units and diagnostics |
| Comparison | `CashUnitComparer` | per-unit, per-note-type and per-physical-unit changes; keyed by device and logical number |
| Monitoring and events | `DeviceStateCache.CashUnitChanges`, `MonitoringEventSource` | CIM units now produce `CashUnitChanged` events with `logical_number`, `physical_unit_id`, `note_id` |
| Event pipeline | `NotificationTranslator`, `DeviceNotification`, `XfsEventDecoderRegistry` | decoded payload fields, `EventName`, `PayloadDecoded`; undecoded CIM events keep raw id, readable size, reason and a 32-byte hex prefix (kept locally, never copied into the journal text) |
| Configuration | `AgentComposition.ApplyCim` | `Xfs:Cim:ReadCashUnits`, `ReadNoteTypes`, `ConfirmedUnits`; `Xfs:Events:CimDecoders` |

Five-device monitoring is unchanged: status reads for card reader, printer, PIN pad, SIU and cash recycler or dispenser are the same calls as in 0.4.0, and a recycler's CIM half is still asked for status only. Only a stand-alone CIM cash-acceptor service gains the two extra read-only queries.

## Identity
- **Logical number** (`usNumber`, as received) is the identity of a unit. It is not assumed to be sequential or unique; a duplicate is kept apart (`L8`, `L8#2`) and flagged.
- **Physical unit id** (`cUnitID`) is carried separately and is never a key. On the DN200V, `69736` is the physical id of logical units 2, 5, 6 and 7, and `08726` of 1 and 4.
- The observation key is `<device>/L<logical number>`; a changed physical id on the same logical number is a `Reconfigured` change.

## Null preservation
A value the service did not report, or that the specification says does not mean what its name suggests, is null, never zero (CWA 16926-15:2022 5.3):
- denomination is null when `ulValues` = 0 (mixed or not applicable); currency is null when `cCurrencyID` is blank;
- the item count is null when `usStatus` = NOVAL (7) and for a retract cassette (`fwType` 4, where `ulCount` counts retract operations);
- a note id keeps no currency or face value unless WFS_INF_CIM_BANKNOTE_TYPES supplies one;
- a structure that fails a specification range check (`fwType` 1..6, `usStatus` 0..9, printable ids, bounded counts) is kept as raw fields, flagged `Decoded = false`, `Unsupported`, and publishes no value;
- a pointer or structure the memory probe cannot confirm is not read; a diagnostic says which.
Every numeric field is also kept by its specification name in `RawFields`.

## Denomination-level counters
`DenominationCounter(NoteId, Currency, Denomination, Count, Basis)`:
- `UnitValue`: the unit's own `ulValues` and `ulCount` (logical units 8, 9 and 10: AED 100, 500 and 1000);
- `NoteNumberList`: one counter per `usNoteID` with `ulCount` (logical unit 5: ids 263 x28, 265 x27 and 271 x2 = 57, which equals the operator-confirmed count); denomination and currency stay null;
- `NoteNumberList+BanknoteTypes`: as above, with currency and face value taken from category 1306 when the service answers it. The face value is in minimum dispense units as reported; the currency exponent (WFS_INF_CIM_CURRENCY_EXP) is not applied.

The DN Test Tool log lists 263 = AED 100, 265 = AED 500, 271 = AED 1000 (see the mapping report). That is a cross-reference to confirm with 1306 or the DN screen. It is **not** hard-coded anywhere.

## Verification state
`CashDataQuality.Verified` is set only for a unit that matches an operator entry in `Xfs:Cim:ConfirmedUnits` (logical number plus every other field the entry names). The Agent never verifies by itself. The confirmation covers identity and decoding, not the live count. Default configuration confirms nothing. See `appsettings.cim-confirmed-units.DN200V.example.json` for the four confirmed DN200V units; it is an example for the operator to place in `appsettings.Local.json`, not a default.

## Events
Decoded only where both the id and the payload layout were read from CWA 16926-15:2022 section 7 and the header listing (CIM_SERVICE_OFFSET 1300 + n):
| Id | Name | Class | Payload |
|---|---|---|---|
| 1301 | WFS_SRVE_CIM_SAFEDOOROPEN | service | none |
| 1302 | WFS_SRVE_CIM_SAFEDOORCLOSED | service | none |
| 1303 | WFS_USRE_CIM_CASHUNITTHRESHOLD | user | WFSCIMCASHIN |
| 1304 | WFS_SRVE_CIM_CASHUNITINFOCHANGED | service | WFSCIMCASHIN |
| 1308 | WFS_SRVE_CIM_COUNTS_CHANGED | service | WFSCIMCOUNTSCHANGED (count, unit number list) |
| 1318 | WFS_SRVE_CIM_DEVICEPOSITION | service | WFSCIMDEVICEPOSITION (one WORD): **not verified** |

1318 is listed as not verified: the only 1318 event seen on a DN200V carried a 3240-byte payload that this structure does not explain. The decoder accepts a payload only when it is plausibly the one-word structure; otherwise the event is delivered as Unknown with its raw id, readable size and a 32-byte hex prefix. Every other CIM id (1300..1399) is delivered the same way. Decoding is on by default and bounded by the memory probe; `Xfs:Events:CimDecoders = false` turns it off.

## Safety
Read only: category 1303 and 1306 are WFSGetInfo queries. A source scan test fails if any CIM source contains an Execute call site. No card, PIN, track or customer data is read or published. The cash-unit list is refused-category tolerant: after InvalidCategory or UnsupportedCategory the category is not asked again for an hour. ProBase is never restarted and hardware is never reset by this code.

## Not done and why
- Server API endpoints and dashboard views for CIM units: not in this release (the scope was the Agent and the shared platform; Fleet Management and Remote Operations are untouched).
- Performance on a DN200V: one extra WFSGetInfo (1303) per CIM status read plus 1306 once an hour; not measured on hardware.
- Units 1, 2, 3, 4, 6, 7: no DN native values yet.
- A real change event with before and after captures: needed to confirm 1304 and 1308 payloads against a DN service provider.
