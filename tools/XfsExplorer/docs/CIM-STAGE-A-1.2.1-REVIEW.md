# DN200V CIM Stage A 1.2.1 review: fwItemType = 0

## Verdict: READY FOR STAGE B (with the conditions at the end)

## 1. What was inspected
All 52 exact-size blocks of the 1.2.1 capture (DN_CimRm4V, category 1303, result 0): the 6-byte WFSCIMCASHINFO, the 10-entry pointer table, ten 88-byte WFSCIMCASHIN, ten 51-byte WFSCIMPHCU, six WFSCIMNOTENUMBERLIST, three WFSCIMNOTENUMBER and the strings. Every block has exactly the size computed from the 3.50 layout (6, 40, 88, 51, 6, 6). The decoder was **not** changed to make anything pass.

## 2. The ten WFSCIMCASHIN structures (read from the bytes at the 3.50 offsets)
| # | usNumber | fwType | fwItemType | cUnitID | currency | usStatus | usNumPhysicalCUs |
|---|---|---|---|---|---|---|---|
| 0 | 1 | 4 RETRACTCASSETTE | 3 (ALL+UNFIT) | 08726 | blank | 0 OK | 1 |
| 1 | 2 | 4 RETRACTCASSETTE | 3 (ALL+UNFIT) | 69736 | blank | 0 OK | 1 |
| 2 | 3 | 1 RECYCLING | 4 (INDIVIDUAL) | 69740 | blank | 7 NOVAL | 1 |
| 3 | 4 | 2 CASHIN | 16 (0x10 LEVEL2) | 08726 | blank | 0 OK | 1 |
| 4 | 5 | 2 CASHIN | 11 (0x0B) | 69736 | blank | 0 OK | 1 |
| 5 | 6 | 6 CDMSPECIFIC | 3 | 69736 | blank | 0 OK | 1 |
| 6 | 7 | 6 CDMSPECIFIC | **0** | 69736 | blank | 0 OK | 1 |
| 7 | 8 | 6 CDMSPECIFIC | **0** | 69737 | AED | 3 LOW | 1 |
| 8 | 9 | 6 CDMSPECIFIC | **0** | 69738 | AED | 3 LOW | 1 |
| 9 | 10 | 6 CDMSPECIFIC | **0** | 69739 | AED | 4 EMPTY | 1 |
Cash counts and denominations are deliberately not listed: they are Stage B, compared with the DN native screen.

## 3. fwItemType = 0 on indexes 6 to 9 (your index numbering)
- **Offset and type are right.** fwItemType is a DWORD at offset 6 (after usNumber at 0 and fwType at 2). Indexes 0 to 5 hold meaningful flag values (3, 3, 4, 16, 11, 3) at that same offset, and every neighbouring field (usNumber 1..10 in order, fwType 1..6, printable cUnitID at 10, currency at 15, usStatus 0..9 at 34, bAppLock 0 at 36, pointers at 40/46) decodes plausibly on all ten. A shifted offset would break those; none does.
- **The specification permits zero.** CWA 16926-15:2022 section 5.3, fwItemType: *"This value is zero for cash units that cannot accept media items, i.e. cash units that can only dispense, or for cash units that are configured not to accept any items."* The defined flags are 0x0001 to 0x0080 (`WFS_CIM_CITYPALL` .. `WFS_CIM_CITYPUNFITINDIVIDUAL`), so the valid range is 0..0xFF, not 1..255.
- **These are CDM-specific units.** All four have fwType = 6 `WFS_CIM_TYPECDMSPECIFIC`, which the spec defines as "A cash unit that is only applicable to the CDM interface" (dispense side), and the spec also says ulCashInCount is zero for that type. The capture shows ulCashInCount = 0 on all four, consistent with it. Three carry currency AED with a LOW, LOW and EMPTY status, as expected for dispense cassettes; the fourth (index 6) has a blank currency. usCDMType values (2, 3, 3, 3) are defined by the CDM specification, which is not in this document, so I do not interpret them.
- Index 5 is also fwType 6 but has fwItemType 3 (non-zero). The spec allows it; it is a vendor behaviour to keep an eye on in Stage B, not an error.
- **Conclusion:** the plausibility rule was wrong, the native decoder and offsets are right.

## 4. Source changes (decoder untouched)
- `cim-definitions.cwa16926-15-3.50.json`: `WFSCIMCASHIN.fwItemType` rule changed from 1..255 to **0..255**. Every plausibility rule now carries a `source` (spec section or header table), shown in the diagnostics.
- `PlausibilityRule.Accepts(...)`: one shared evaluator used by the live decoder and the offline reader; `PlausibilityRule.Source`.
- New `LayoutBlockReader`: reads the scalar fields of a captured block from bytes with the same layout (no native memory), so exported evidence can be re-checked offline.
- Version 1.2.2.

## 5. Regression tests (`CimDnEvidenceTests`, 16 new cases over the real evidence)
52 blocks with exact sizes; root usCount 10 and ten non-null table entries; each of the ten units' number, type, item type, unit id, currency, status and physical count at the 3.50 offsets (theory with ten rows); fwItemType 0 and ulCashInCount 0 on the CDM-specific units; **corrected rule accepts all ten, the old 1..255 rule rejects exactly indexes 6, 7, 8, 9**; values outside the flag mask (0x100) or type range (9) are still rejected; all ten physical units and the note list fit. The original capture is preserved unmodified at `tools/XfsExplorer/tests/evidence/DN200V-StageA-1.2.1/CimCashUnits.json` (exact-size blocks only, no surrounding memory), and the original zip is kept in the project files.

## 6. Stage B readiness
Everything Stage A needed to show, it showed: category 1303 accepted, root count 10, 4-byte pointers, pack 1, every structure and nested pointer relationship consistent with 3.50, no unsafe pointer, no decode error. Nothing in the evidence argues for a different layout.

Conditions for the Stage B run:
1. Use the **1.2.2** package and its definitions file. The definitions file inside the zip you sent is byte-identical to the 1.2.0 file and contains no plausibility rules, yet the capture shows plausibility lines, so the run used a different file. Provenance should be clean for the final evidence.
2. Supply `--dn-native` values for all ten units from the DN screen, keyed by `logicalId` (usNumber 1..10). **Do not key on cUnitID**: it repeats across logical units (69736 appears five times, 08726 twice).
3. Denomination caution: the Explorer's `denomination` is `ulValues`, a per-note value in minimum dispense units, which is zero for mixed or non-applicable units (six of the ten have a blank currency). Compare denomination only where the DN shows a single note value, and expect per-note-ID counts for the rest to come from `lpNoteNumberList` (note IDs), which need WFS_INF_CIM_BANKNOTE_TYPES to turn into denominations (not queried here).
4. Stage B is still read-only (one 1303 query). Pass criteria: `Decoded`, zero decode errors, zero `Mismatch` rows, counters unchanged afterwards.
