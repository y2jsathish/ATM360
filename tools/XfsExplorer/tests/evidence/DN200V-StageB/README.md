# DN200V Stage B: operator-confirmed cash units (fixture)

`dn-confirmed-units.json` is in the `--dn-native` format. It holds ONLY the four logical units the operator confirmed against the DN native diagnostics on 2026-12-15 (units 5, 8, 9, 10). A field that is null was not part of the confirmation and compares as NotCompared.

Provenance and limits:
- The values were reported by the operator in the project thread. The Stage B export files (CimCashUnits.json/.md, CIMLogicalUnits.json) were NOT supplied to the engineer, so this fixture is the operator's confirmation, not an Explorer export.
- The Stage A 1.2.1 capture (2026-12-15 06:34 UTC, `tests/evidence/DN200V-StageA-1.2.1`) was decoded independently and agrees with all four units: note count, currency, denomination (`ulValues`), status and physical id. The regression tests assert that agreement.
- Logical units 1, 2, 3, 4, 6 and 7 are NOT in this fixture and are NOT certified.
- Denomination: the DN shows AED 100, 500 and 1000 and `ulValues` is 100, 500 and 1000. `ulValues` is expressed in minimum dispense units; equality implies a currency exponent of 0 here, but WFS_INF_CIM_CURRENCY_EXP was not queried.
