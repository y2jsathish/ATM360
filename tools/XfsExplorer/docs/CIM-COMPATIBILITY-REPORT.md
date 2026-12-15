# CIM cash-unit layout: compatibility report (CEN/XFS 3.50 vs 3.10 vs DN200V)

## 1. What was verified against the official 3.50 specification
Source: CWA 16926-15:2022, section 5.3 and section 12 "C - Header file" (xfscim.h, Version 3.50, November 18 2022), [CEN/CENELEC release 3.50](https://www.cencenelec.eu/media/CEN-CENELEC/AreasOfWork/CEN%20sectors/Digital%20Society/CWA%20Download%20Area/XFS/CWA16926_Release350/cwa16926_part15.pdf).

| Item | Result |
|---|---|
| `WFS_INF_CIM_CASH_UNIT_INFO` | `CIM_SERVICE_OFFSET + 3`; `CIM_SERVICE_OFFSET = WFS_SERVICE_CLASS_CIM * 100 = 1300` |
| Category | **1303 confirmed** (status is 1301, already working on the DN) |
| Packing | `#pragma pack (push, 1)` in the header |
| Input | None (no input parameter) |
| Pointer width | 4 bytes in the 32-bit Explorer on the DN (pointers are `LP...`); decoder uses the process pointer size |
| Output | `LPWFSCIMCASHINFO`; errors: only the generic XFS error codes |

Structures (offset : field, x86, pack 1):
- **WFSCIMCASHINFO** (6 bytes): 0 `usCount` USHORT, 2 `lppCashIn` pointer to an array of pointers to WFSCIMCASHIN.
- **WFSCIMCASHIN** (88 bytes): 0 usNumber(2), 2 fwType DWORD, 6 fwItemType DWORD, 10 cUnitID[5], 15 cCurrencyID[3], 18 ulValues, 22 ulCashInCount, 26 ulCount, 30 ulMaximum, 34 usStatus(2), 36 bAppLock BOOL(4), 40 lpNoteNumberList ptr, 44 usNumPhysicalCUs(2), 46 lppPhysical ptr (array of pointers), 50 lpszExtra ptr (key=value list, double-NUL), 54 lpusNoteIDs ptr (zero-terminated USHORT list), 58 usCDMType WORD(2), 60 lpszCashUnitName ptr, 64 ulInitialCount, 68 ulDispensedCount, 72 ulPresentedCount, 76 ulRetractedCount, 80 ulRejectCount, 84 ulMinimum.
- **WFSCIMPHCU** (51 bytes): 0 lpPhysicalPositionName ptr, 4 cUnitID[5], 9 ulCashInCount, 13 ulCount, 17 ulMaximum (deprecated in 3.50, real value from WFS_INF_CIM_CASH_UNIT_CAPABILITIES), 21 usPStatus(2), 23 bHardwareSensors BOOL, 27 lpszExtra ptr, 31 ulInitialCount, 35 ulDispensedCount, 39 ulPresentedCount, 43 ulRetractedCount, 47 ulRejectCount.
- **WFSCIMNOTENUMBERLIST** (6): 0 usNumOfNoteNumbers, 2 lppNoteNumber (array of pointers to WFSCIMNOTENUMBER). **WFSCIMNOTENUMBER** (6): 0 usNoteID, 2 ulCount.
- Values: fwType 1 RECYCLING, 2 CASHIN, 3 REPCONTAINER, 4 RETRACTCASSETTE, 5 REJECT, 6 CDMSPECIFIC; usStatus/usPStatus 0 OK, 1 FULL, 2 HIGH, 3 LOW, 4 EMPTY, 5 INOP, 6 MISSING, 7 NOVAL, 8 NOREF (not used in CIM), 9 MANIP.
Offsets are derived by hand from the header and asserted by automated tests (`CimSpecLayoutTests`), and the definitions file carries `expectedSizesX86`, which the loader enforces.

Spec facts that shape the output: there is **no logical capacity field** (logical `Capacity` stays null; physical `ulMaximum` is reported as physical capacity but is deprecated and may be 0); logical `ulMaximum` is the HIGH threshold count (0 means hardware sensors decide); `ulValues` is in minimum dispense units and 0 for mixed or no currency; reject and retract counts are `ulRejectCount` and `ulRetractedCount`; per-denomination note counts live in `lpNoteNumberList` (note IDs, which map to denominations through WFS_INF_CIM_BANKNOTE_TYPES, a separate category not queried here).

## 2. 3.50 against 3.10
**Not done, and not guessed.** The 3.10 `XFSCIM.H` was mentioned but was not attached to the project, and this specification only says changes 3.10 to 3.20 to 3.30 to 3.40 are described in separate "CIM Migration" documents, which are not in the PDF. Which fields were added after 3.10 therefore cannot be stated from the material available. To finish this comparison, upload the 3.10 `XFSCIM.H` (and, if possible, the 3.20 to 3.50 migration documents). Until then the safe behaviour is built in: a service provider that returns a shorter older structure cannot make the decoder read past it, because every field read is checked against the readable memory (test `A_shorter_older_layout_cannot_be_decoded_as_3_50...`), and Stage B compares the decoded values with the DN native screen.

## 3. DN200V
Known on the DN: class CIM, XFS 3.50, category 1301 works. **Unknown until the field test:** whether category 1303 is accepted and whether the returned structure is the 3.50 layout. Status of the definitions: verified against the specification, not against the DN.

## 4. Safety
WFSGetInfo only, one query per run, stop on InvalidCategory or UnsupportedCategory with no retry and no other category, no counter change, no transaction interference, no execute call (the source test that forbids execute call sites still passes).
