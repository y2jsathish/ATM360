# DN200V CIM Stage A review (Explorer 1.2.0 evidence, DN_CimRm4V, category 1303)

## Verdict: NOT READY FOR STAGE B

Stage A proves the query works and the top of the structure fits CEN/XFS 3.50. It does **not** contain a single WFSCIMCASHIN structure, so no unit field, offset or size could be checked, and the capture itself had defects (below). Fix, repeat Stage A with 1.2.1, then decide.

## What the evidence proves (all read directly from the bytes in `CimCashUnits.json`)
| Check | Result |
|---|---|
| Definitions file in the package vs the repository file | Identical (same JSON content) |
| Query | `WFSGetInfo` 1303, `DN_CimRm4V`, result code 0, 184 ms. 1303 is accepted by the DN CIM service provider |
| Root structure (WFSCIMCASHINFO, 6 bytes on x86) | `0A 00` = usCount **10**; `10 1B 0F 0B` = lppCashIn **0x0B0F1B10** (a pointer at offset 2, so pack-1, not 4-aligned, exactly as the 3.50 header lays it out) |
| lppCashIn target (the pointer table) | At 0x0B0F1B10 the first 40 bytes are **ten non-null 4-byte pointers (0x0A3E7B98, 0x0A3E73A0, 0x0A3E7418, 0x0A3E7490, 0x0A3E7AA8, 0x0A3E7D00, 0x0A3E7148, 0x0A3E7D78, 0x0A3E79B8, 0x0A3E7940) followed by zero**. Ten pointers for usCount = 10 is consistent with the 3.50 "array of pointers to WFSCIMCASHIN" |
| Pointer width | 4 bytes: confirmed by the table stride |

So: count, pointer relationship and pointer width are consistent with 3.50. That is the whole of what is proven.

## What the evidence cannot show
- **None of the ten WFSCIMCASHIN structures (0x0A3E7xxx) is in the capture.** Not one of the 49 regions starts at, or contains, any of the ten pointers. A scan of all 262,144 captured bytes for a 3.50-shaped WFSCIMCASHIN (usNumber 1..10, fwType 1..6, valid fwItemType flag, printable cUnitID and cCurrencyID) found **0 candidates**, and no currency code (AED, USD, XTS) appears anywhere.
- Therefore the field order, the 88-byte size, the status values, usNumPhysicalCUs, the physical-unit pointers and the 3.50-versus-older question are **all unverified**. No count or denomination exists in the evidence, and none is stated here.

## Defects in the capture (Explorer 1.2.0)
1. **Budget starvation.** The result carries no length, so 1.2.0 copied 64 KB of the heap around the 6-byte root and treated every pointer-looking word, at every byte offset, as a pointer. That produced about 48 junk depth-1 regions of 4096 bytes, which used the whole 262,144-byte budget before the walk reached depth 2, where the real structures are. Breadth-first order plus heuristics is the wrong tool once a layout exists. "Budget reached" was the symptom.
2. **Unrelated process memory was copied into the evidence.** The junk regions contain ASCII from other parts of the process (file paths under `C:\ProBase\bin` and `Agilis Power\Logger`, environment-style strings such as `ClassPath=` and `PATHEXT=`, `SQLite format 3` buffers, .NET runtime and ICU text, other service names). I found no 13 to 19 digit runs, but unrelated heap memory can contain anything. **Treat the Stage A JSON as sensitive: do not forward it, and delete copies you do not need.** The Explorer must never copy memory beyond a structure's size.
3. No pointer in the exported regions was unsafe to read (every read was probe-confirmed, no fault, 184 ms), but they are false-positive "pointers" (for example 0x00BEA662, 0x0969A859) and are not evidence.

## Corrections made in Explorer 1.2.1
- **Layout-guided capture:** with a layout, the walk reads only exact structure sizes (6-byte root, `count` pointers for the table, 88 bytes per WFSCIMCASHIN, 51 per physical unit, strings to their terminator) and labels each block with its layout path. No surrounding heap is copied. This works with `verified:false`, and no value is decoded or published in that mode.
- **Heuristic scan is a fallback only** (no layout): 256-byte root, 256-byte regions, 16 regions, 8 KB total, depth 2.
- **Plausibility report:** the definitions file now carries rules from the spec's value tables (fwType 1..6, status 0..9, flags 0x01..0xFF, printable unit and currency ids, counts within bounds). Stage A reports "N of M plausible" per field, without printing any count or denomination, so the 3.50 fit can be judged from the diagnostics alone.
- Tests: exact-size copy (a 4 KB block full of pointer-like words yields only structure-sized blocks), plausibility counting, rule validation.

## Gate for Stage B (all required)
1. Repeat Stage A with 1.2.1 and `--raw-only`.
2. Result contains ten WFSCIMCASHIN blocks of 88 bytes each (or a clear diagnostic saying why not).
3. Every plausibility line reads `10 of 10` (or `M of M`) for WFSCIMCASHIN.usNumber, fwType, usStatus, cUnitID and cCurrencyID.
4. No decode Error diagnostics for pointers.
5. Then, and only then, Stage B with `--dn-native` values from the DN diagnostics screen.
If step 3 fails, the DN returns something other than the 3.50 WFSCIMCASHIN, and the raw 88-byte blocks (not surrounding heap) are what is needed to derive the layout. That is also when the 3.10 header comparison becomes useful.
