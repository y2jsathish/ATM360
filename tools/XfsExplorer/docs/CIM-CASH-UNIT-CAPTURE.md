# CIM cash-unit information capture (Explorer 1.1.0)

Read-only. One `WFSGetInfo` on the CIM service, raw evidence kept, optional decoding, JSON and Markdown report, comparison with the DN native diagnostics.
No `WFSExecute`, no counter change, no command that moves cash. Do not run it during a customer transaction; it only reads, but a lab ATM should be out of service.

## Status of the native decoding: BLOCKED on missing definitions
The CIM cash-unit category number and the structure layout are **not built into the Explorer**, because no CEN/XFS header or DN header was available in this repository or in the DN200V captures, and they were not guessed.
The Explorer has already proven on the DN200V that class CIM, XFS 3.50, category **1301** (status) works. That is the only CIM category verified so far.

Exact missing inputs (either one is enough):
1. `XFSCIM.H` from the DN ProBase / XFS SDK install on the ATM (usually under the XFS `include` folder), for the cash-unit-info category define and the structures it references (cash-in unit, physical unit, note-number list) and their status/type defines.
2. The DN XFS 3.50 SDK or vendor documentation page that lists the same.

The names to look for (from CWA 16926-15, [CEN/CENELEC release 3.50](https://www.cencenelec.eu/media/CEN-CENELEC/AreasOfWork/CEN%20sectors/Digital%20Society/CWA%20Download%20Area/XFS/CWA16926_Release350/cwa16926_part15.pdf), section 5.3, read by text extraction, so order and types are **not** verified) are listed in `cim-definitions.template.json`.

## What works without the header
- Everything except decoding: argument and definitions validation, the single read-only query (once a category is supplied), bounded raw capture of the result buffer **and** of every pointer target that is provably readable, hex dumps, diagnostics, JSON and Markdown export, comparison with DN native values, tests.
- With no definitions file the Explorer sends **no** cash-unit query at all and reports `NotConfigured`.
- With a definitions file that has `"verified": false` it sends the query and keeps the raw evidence only (`RawOnly`). Send that raw evidence to engineering and they can derive the layout.
- With `"verified": true` it decodes with the layout in the file. `verified` is your attestation that every number and field was copied from `source`.

## Memory safety
x86 process, 4-byte pointers, pack-1 sequential layout (the same convention the existing CDM and CIM-status decoders use on the DN). The XFS result carries no length, so every read, including every nested pointer, is checked with a readability probe first; unreadable or null pointers, counts above 256, nesting beyond 4, strings without a terminator within 256 bytes and more than 8192 nodes each end that branch with a diagnostic and never an exception. The WFSRESULT is freed exactly once, after decoding.

## Running it (no window needed)
```
ATM360.XfsExplorer.exe --cim-cash-units --service DN_CimRm4V --definitions C:\lab\cim-definitions.json --dn-native C:\lab\dn-values.json --out C:\lab\cim-out
```
`--definitions` and `--dn-native` are optional; `--timeout` is 1..300 seconds. The result line goes to `%TEMP%\ATM360-XfsExplorer-startup.log`. Exit codes: 0 decoded or raw evidence kept, 1 not configured / failed query / decode failed, 2 a file was rejected (nothing was sent to the device), 3 the service did not connect, 64 bad arguments.
The WPF window has no new tab yet; the same capture is available to code as `ExplorerSession.CaptureCimCashUnitsAsync`, and the normal **Export** now also writes the last capture.

## Output files
- `CimCashUnits.json`: status, category, definitions source, units (logical id, physical id, currency, denomination, note count, status, capacity, threshold, reject and retract counts, physical units; every field null when not decoded or not mapped, never zero), raw regions with hex, diagnostics, comparison rows.
- `CimCashUnits.md`: the certification report: what was queried, what was decoded, what was not, comparison table, and an explicit "Not performed" line when no DN values were supplied.

## DN native values file
```json
[ { "logicalId": 1, "currency": "AED", "denomination": 100, "noteCount": 250, "status": "Ok" } ]
```
Copy the numbers from the DN native diagnostics screen. A field you leave out is reported `NotCompared`. Never type PAN, card or customer data; none is needed.

## DN200V field-test checklist (nothing below has been run on hardware)
1. ATM out of service, no transaction in progress, ProBase left running as is (do not restart it or reset hardware).
2. Install the 1.1.0 package; keep the previous package folder.
3. Start the Explorer normally; confirm `DN_CimRm4V` connects and CIM status (1301) is Online, as before.
4. **Stage A, raw evidence:** obtain `XFSCIM.H`, create `cim-definitions.json` from the template with `source`, the cash-unit category and `verified:false`. Run the command above without `--dn-native`. Expect `RawOnly`. If the result code is `-19` or `-49` the category is wrong or unsupported: stop and report it, do not try neighbouring numbers.
5. Send the whole `--out` folder (JSON, MD, package zip) back.
6. **Stage B, decode:** after engineering confirms the layout, set `verified:true`, record the DN native values for the same moment, run with `--dn-native`. Expect `Decoded` and a comparison with zero `Mismatch` rows.
7. Re-run Stage B after the DN diagnostics screen refreshes to confirm repeatability; confirm the DN native counters are unchanged afterwards.
8. Record: ATM, date, service name, Explorer version, pass/fail per step. Do not call the feature DN-validated until Stage B passes with evidence attached.
