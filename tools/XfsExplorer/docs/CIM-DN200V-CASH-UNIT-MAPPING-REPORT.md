# DN200V CIM cash-unit mapping report (Explorer 1.3.1)

Status: **4 of 10 logical units confirmed against the DN native diagnostics. 6 of 10 decoded and structurally consistent, NOT confirmed. Not all ten units are certified.**
Sources: the operator's Stage B confirmation (2026-12-15), the Stage A 1.2.1 capture (06:34 UTC, exact-size blocks), CWA 16926-15:2022 (CIM) and CWA 16926-5:2022 (CDM) 3.50 headers. The Stage B export files themselves were not supplied; the confirmed values are preserved as `tests/evidence/DN200V-StageB/dn-confirmed-units.json`.

## 1. Confirmed units (operator vs DN native; independently equal in the Stage A bytes)
| Logical # | Physical id | Position | Currency / denomination | Note count | Status | Note |
|---|---|---|---|---|---|---|
| 5 | 69736 | SLOT5 | none (mixed) | 57 | OK | CASHIN. Note list: ids 263 x28, 265 x27, 271 x2 = 57, which equals the confirmed count (independent check of the ulCount offset) |
| 8 | 69737 | SLOT1 | AED 100 | 4 | Low | dispense cassette (CDM_TYPEBILLCASSETTE) |
| 9 | 69738 | SLOT2 | AED 500 | 4 | Low | dispense cassette |
| 10 | 69739 | SLOT3 | AED 1000 | 0 | Empty | dispense cassette |
`ulValues` equals the DN denomination (100, 500, 1000); it is in minimum dispense units, so this implies a currency exponent of 0 here (WFS_INF_CIM_CURRENCY_EXP not queried).

## 2. Units not confirmed against the DN (decoded values are raw, unverified)
Nothing here is assumed to be a denomination-bearing cassette. `ulValues` is 0 and the currency is blank on all of them, so denomination and currency are **null**.
| Logical # | Physical id / position | fwType | usCDMType | Status (logical / physical) | What the structure says | Reported values |
|---|---|---|---|---|---|---|
| 1 | 08726 / HEADUNIT.RET | RETRACTCASSETTE | RETRACTCASSETTE | OK / OK | head-unit retract | note count null (retract ulCount counts retract operations) |
| 2 | 69736 / SLOT5.RET | RETRACTCASSETTE | 0 (CIM only) | OK / OK | retract of slot 5 | note count null (as above) |
| 3 | 69740 / SLOT4 | RECYCLING | RECYCLING | **NOVAL** / NOVAL | recycling unit with no valid values | note count null (spec: values not available) |
| 4 | 08726 / HEADUNIT | CASHIN | 0 (CIM only) | OK / **EMPTY** | head-unit cash-in compartment | count reported 0, but logical OK and physical EMPTY disagree |
| 6 | 69736 / COMPARTMENT1.RET | CDMSPECIFIC | RETRACTCASSETTE | OK / OK | CDM-side retract compartment | count 0 as reported |
| 7 | 69736 / COMPARTMENT1.REJ | CDMSPECIFIC | REJECTCASSETTE | OK / OK | CDM-side reject compartment | count 0 as reported |
Physical ids repeat across logical units (69736 is the physical id of logical units 2, 5, 6 and 7; 08726 of 1 and 4), so a physical id must never be used as a logical key; the logical number is `usNumber`. The roles above come from the structure's own type fields and position names plus the CDM type values in CWA 16926-5; they are an interpretation to be confirmed, not DN-certified facts.

## 3. Explorer changes (1.3.1; the native structure layout is unchanged)
- `nullRules` in the 3.50 definitions make a canonical value null where the spec says it is not what the field name suggests: denomination when `ulValues` = 0, note count when status is NOVAL, note count for retract cassettes. Raw values stay in the decoded tree and in `CIMLogicalUnits.json` (`RawFields`).
- `cdmTypeLabels` (from CWA 16926-5) add the CDM role to the inventory (`CdmTypeLabel`).
- The DN comparison now also checks the physical id (it must be one of the logical unit's WFSCIMPHCU ids), separately from the logical number.
- Fixtures and 9 new regression cases (confirmed units row by row, logical versus physical ids, null handling, roles, unit 4 status disagreement, unit 5 note-list sum).

## 4. Evidence still needed to complete Phase 15E
1. **Stage B exports** (CimCashUnits.json/.md, CIMLogicalUnits.json) for the record, from 1.3.x.
2. **DN native values for units 1, 2, 3, 4, 6, 7**: counts and status as the DN shows them (including what the DN shows for unit 3, SLOT4 recycling, and for unit 4, HEADUNIT, whose logical and physical status disagree). Until then they stay uncertified.
3. **Note-id to denomination** for unit 5 (ids 263, 265, 271): WFS_INF_CIM_BANKNOTE_TYPES, or the DN screen. (The 2026-12-10/11 DN Test Tool log lists 263 = AED 100, 265 = AED 500 and 271 = AED 1000, which would give 28 x 100 + 27 x 500 + 2 x 1000; this is a cross-reference to be confirmed, not a certified value.)
4. **A real change event with before and after captures**: a controlled deposit or replenishment on a lab ATM, with a 1303 capture before and after and the events in between. The CIM event ids are now readable from the spec header (CIM_SERVICE_OFFSET 1300 + n): 1301 safe door open, 1302 safe door closed, 1303 cash-unit threshold, **1304 cash-unit info changed**, 1308 counts changed. The earlier lab observation of 1301 and 1302 matches; the observed 1318 is DEVICEPOSITION in the header and its 3240-byte payload does not look like that structure, so it stays unexplained. No event decoder is implemented yet.
5. **Agent-side work**: the CIM cash-unit reader, snapshot comparison and CIM event decoders are implemented in the Agent 0.5.0 (see `docs/deployment/phase15e/PHASE-15E-AGENT-CIM-INTEGRATION.md`) and tested on these fixtures. Still not done: cash API endpoints, dashboard views and performance measurements.
6. **Physical-unit status for multi-physical logical units**: every logical unit here has exactly one physical unit; a unit with several has not been seen.

## 5. Verdict
Phase 15E is not complete. Logical units 5, 8, 9, 10 are confirmed against the DN native diagnostics. Units 1, 2, 3, 4, 6, 7 are decoded and structurally consistent only. No claim is made that all ten are certified.
