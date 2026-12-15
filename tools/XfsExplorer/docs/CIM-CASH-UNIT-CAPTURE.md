# CIM cash-unit information capture (Explorer 1.3.0)

Read-only. One `WFSGetInfo` on the CIM service, raw evidence kept, optional decoding, JSON and Markdown report, comparison with the DN native diagnostics.
No `WFSExecute`, no counter change, no command that moves cash. Do not run it during a customer transaction; it only reads, but a lab ATM should be out of service.

## Definitions (1.2.0): taken from the official 3.50 header text
`cim-definitions.cwa16926-15-3.50.json` is generated from CWA 16926-15:2022 section 12, "C - Header file" (xfscim.h Version 3.50, `#pragma pack(push, 1)`), read from the [CEN/CENELEC release 3.50 PDF](https://www.cencenelec.eu/media/CEN-CENELEC/AreasOfWork/CEN%20sectors/Digital%20Society/CWA%20Download%20Area/XFS/CWA16926_Release350/cwa16926_part15.pdf). Verified in that header: `WFS_INF_CIM_CASH_UNIT_INFO = CIM_SERVICE_OFFSET + 3` with `CIM_SERVICE_OFFSET = 13 * 100`, so the category is **1303**; the field order and types of WFSCIMCASHINFO, WFSCIMCASHIN, WFSCIMPHCU, WFSCIMNOTENUMBERLIST and WFSCIMNOTENUMBER; and the status and type values.
"verified" means verified **against the 3.50 specification**. That the DN200V service provider returns exactly this layout is **not** proven: the Stage A raw capture and the comparison with the DN native diagnostics decide it. See [CIM-COMPATIBILITY-REPORT.md](CIM-COMPATIBILITY-REPORT.md).

## Behaviour by definitions state
- Everything except decoding: argument and definitions validation, the single read-only query (once a category is supplied), bounded raw capture of the result buffer **and** of every pointer target that is provably readable, hex dumps, diagnostics, JSON and Markdown export, comparison with DN native values, tests.
- With no definitions file the Explorer sends **no** cash-unit query at all and reports `NotConfigured`.
- With a definitions file that has `"verified": false` it sends the query and keeps the raw evidence only (`RawOnly`). Send that raw evidence to engineering and they can derive the layout.
- With `"verified": true` it decodes with the layout in the file. `verified` is your attestation that every number and field was copied from `source`.

## Memory safety
x86 process, 4-byte pointers, pack-1 sequential layout (the same convention the existing CDM and CIM-status decoders use on the DN). The XFS result carries no length, so every read, including every nested pointer, is checked with a readability probe first; unreadable or null pointers, counts above 256, nesting beyond 4, strings without a terminator within 256 bytes and more than 8192 nodes each end that branch with a diagnostic and never an exception. The WFSRESULT is freed exactly once, after decoding.

## Running it (no window needed)
```
ATM360.XfsExplorer.exe --cim-cash-units --service DN_CimRm4V --definitions C:\lab\cim-definitions.json --dn-native C:\lab\dn-values.json --out C:\lab\cim-out [--raw-only]
```
`--definitions` and `--dn-native` are optional; `--timeout` is 1..300 seconds. The result line goes to `%TEMP%\ATM360-XfsExplorer-startup.log`. Exit codes: 0 decoded or raw evidence kept, 1 not configured / failed query / decode failed, 2 a file was rejected (nothing was sent to the device), 3 the service did not connect, 64 bad arguments.
The WPF window has no new tab yet; the same capture is available to code as `ExplorerSession.CaptureCimCashUnitsAsync`, and the normal **Export** now also writes the last capture.

## Output files
- `CimCashUnits.json`: status, category, definitions source, units (logical id, physical id, currency, denomination, note count, status, capacity, threshold, reject and retract counts, physical units; every field null when not decoded or not mapped, never zero), raw regions with hex, diagnostics, comparison rows.
- `CimCashUnits.md`: the certification report: what was queried, what was decoded, what was not, comparison table, and an explicit "Not performed" line when no DN values were supplied.

## Inventory-only mode (1.3.0): logical units and physical ids, no DN values file
```
ATM360.XfsExplorer.exe --cim-cash-units --inventory --service DN_CimRm4V --definitions cim-definitions.cwa16926-15-3.50.json --out C:\lab\cim-inv
```
One read-only `WFSGetInfo` 1303, decoded with the verified 3.50 definitions. No `--dn-native` / `dn-values.json`, no execute call. `--inventory` needs `--definitions` and cannot be combined with `--raw-only`.
- **Logical units:** `WFSCIMCASHIN.usNumber` of every unit, listed as received in array order. It is **not** assumed to be sequential, contiguous or unique; a duplicate or missing number is reported as a warning, never repaired.
- **Physical units:** `WFSCIMPHCU.cUnitID` (and the position name) are listed separately under each logical unit. The logical `cUnitID` text is kept as `LogicalUnitIdText` and is not used as a key (it repeats on the DN200V).
- **Raw values and diagnostics:** every scalar field of each unit and physical unit as decoded (`RawFields`), the decode and plausibility diagnostics, and the exact-size raw blocks (`RawBlocks`).
- **Label:** every export states "UNVERIFIED against DN diagnostics" until Stage B compares it with the DN native tool.
- **Files:** `CIMLogicalUnits.json`, `CIMLogicalUnits.txt` (the on-screen table), plus the normal `CimCashUnits.json/.md`. The table is also written to the startup log. From code: `ExplorerSession.CaptureCimInventoryAsync`.
Exit code 0 when decoded, 1 when the query failed or decoding failed.

## DN native values file
```json
[ { "logicalId": 1, "currency": "AED", "denomination": 100, "noteCount": 250, "status": "Ok" } ]
```
Copy the numbers from the DN native diagnostics screen. A field you leave out is reported `NotCompared`. Never type PAN, card or customer data; none is needed.

## DN200V read-only test procedure (nothing below has been run on hardware)
Uses `WFSGetInfo` category 1303 only. No execute call exists in this code path, and nothing writes to the device.
1. ATM out of service, no transaction in progress. Do not restart ProBase or reset hardware. Keep the 1.1.0 folder; install 1.2.0 beside it.
2. Start the Explorer normally and confirm `DN_CimRm4V` connects and CIM status (1301) is Online, as already seen on the DN.
3. On the DN native diagnostics screen, note each CIM cash unit (logical number, currency, denomination, count, status) into `dn-values.json` (format below). Note the time.
4. **Stage A, raw only (one query):**
   `ATM360.XfsExplorer.exe --cim-cash-units --service DN_CimRm4V --definitions cim-definitions.cwa16926-15-3.50.json --raw-only --out C:\lab\cim-A`
   Expected: `RawOnly`, with the layout-guided blocks (88 bytes per WFSCIMCASHIN) and `plausibility` lines in the diagnostics. 1.2.1 copies only exact structure sizes; the 1.2.0 capture copied surrounding heap and must be treated as sensitive. See [CIM-STAGE-A-REVIEW.md](CIM-STAGE-A-REVIEW.md). If the query fails with InvalidCategory (-19) or UnsupportedCategory (-49) the run stops: no other category is tried, no retry. Report it with the folder.
5. **Stage B, decode and compare (one query):** same command without `--raw-only`, plus `--dn-native C:\lab\dn-values.json --out C:\lab\cim-B`.
   Expected: `Decoded`, and in `CimCashUnits.md` every compared row `Match`. Any `Mismatch`, a decode Error diagnostic, or implausible values (huge counts, garbage currency) mean the DN does not return the 3.50 layout: stop and send both folders.
6. Confirm afterwards that the DN native diagnostics counts are unchanged.
7. Send `cim-A` and `cim-B` (JSON, MD, package zip). Do not call the feature DN-validated until Stage B matches with the evidence attached.

Acceptance: Stage A RawOnly with a non-empty raw graph; Stage B Decoded, zero Mismatch rows, zero decode Errors, counters unchanged.
