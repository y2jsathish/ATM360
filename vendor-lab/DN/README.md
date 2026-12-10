# Diebold Nixdorf certification lab

Everything for certifying ATM360 against Diebold Nixdorf hardware lives in this folder.

| File | Purpose |
|---|---|
| `procedure.md` | Human-readable test procedure, generated from the catalogue. Do not edit by hand; run `init` to regenerate. |
| `testcases.json` | The same cases as data. |
| `results.json` | **You edit this.** One entry per case: outcome, tester, time, evidence, notes. Fill the `environment` block first. |
| `pilot.json` | Field pilot figures (ATM count, dates, mismatches, false alerts, missed faults). |
| `evidence/` | Traces, logs, API captures, screenshots. Add files with `add-evidence` so the SHA-256 is recorded. |

## Working rules
1. Fill `environment` (ATM model, firmware, XFS manager, SP, Windows, ATM360 build) before running anything.
2. Set `devicesInScope` to the device types physically fitted. Cases for other devices become NotApplicable.
3. Run each case, then record the outcome. A Pass or Fail needs a tester, a time and every evidence kind the case lists. A Fail needs a defect reference.
4. NotApplicable and Blocked need a written reason.
5. Never put PINs, key material, track data or full card numbers in evidence. Case PN-004 checks this; any hit is a Critical defect.
6. `validate` checks structure and evidence hashes. `report` produces the workbook, report and dashboard.