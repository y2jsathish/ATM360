# Phase 15B: Multi-vendor certification framework

Project: `src/Certification/ATM360.VendorCertification` (command-line tool, runs anywhere, needs no hardware). Tests: `tests/ATM360.VendorCertification.Tests` (32). Lab folders: `vendor-lab/{DN,NCR,Hyosung,GRG,OKI}`.

## 1. What this is, and what it is not
It is the machinery to run, evidence, judge and report a vendor certification, plus the test catalogue and matrices. It is **not** a certification result: no vendor hardware was available, so every vendor starts, and ships, as **NotCertified** with every case NotRun. `vendor-lab/VendorCertificationReport.xlsx` in this commit shows exactly that, which is the honest state.

## 2. Flow
```mermaid
flowchart LR
  C[Catalogue: 9 device types + vendor level] --> I[init: vendor-lab/V/ procedure, testcases, blank results]
  I --> L[Lab run on real ATM: execute cases]
  L --> E[collect-traces / add-evidence: copy file + SHA-256]
  E --> R[results.json]
  R --> V[validate: structure, evidence hashes, verdict]
  P[pilot.json: field pilot] --> V
  A[acceptance-criteria.json] --> V
  V -->|exit 0 / 1 / 2| CI[Pipeline gate]
  V --> X[report: xlsx, dashboard, summary.json]

```

## 3. Catalogue
54 cases per vendor (44 mandatory), identical across vendors so every vendor is held to the same bar (a test asserts this). Ids look like `NCR-CD-002`.

| Group | Cases | Notes |
|---|---|---|
| Vendor level (GEN) | 7 | XFS constants vs vendor headers, vendor detection, versions recorded, XFS manager outage, 24 h soak, no interference with transactions, vendor extras capture |
| Card reader, Cash dispenser, Recycler, Printer, PIN pad, SIU | 7, 8, 6, 6, 4, 7 | Baseline, each fault, recovery. PN-004 checks no PIN or key material reaches logs or evidence |
| Deposit | 5 | **Partial** support: read through the CIM translator, no device class of its own yet |
| Barcode reader, Camera | 2 each | **Not monitored today.** Only prove the agent is not disturbed, and capture status for a future release |

Each case has preconditions, steps, expected result, pass criteria, mandatory or recommended, severity and the evidence kinds required (XFS trace, agent log, API capture, screenshot, device snapshot). Human-readable procedures are generated into `vendor-lab/<V>/procedure.md`.

Case GEN-001 matters most: the XFS constants in `XfsStatusCodes.cs` were written from the CEN/XFS specification without the vendor headers (the file says so). This case makes confirming them against each vendor's SDK a gated certification step.

## 4. Matrices
- **Capability matrix**: device by capability, what ATM360 does with it, the monitoring level, and a per-vendor confirmation column (Unconfirmed, Confirmed, NotSupported) filled from `results.json`.
- **Mapping matrix**: every raw XFS value to its ATM360 value and signal. A test runs **every row through the real `StatusMapping` code**, so the matrix cannot drift from the code.
- **XFS compatibility matrix**: class, device, minimum spec version, notes, and the SP version verified per vendor (from the lab environment block).

The spec-version column is my reading of the CEN/XFS 3.x series and should be checked by whoever owns the vendor relationships.

## 5. Acceptance criteria (`vendor-lab/acceptance-criteria.json`, overridable)
| Rule | Requirement |
|---|---|
| Mandatory applicable cases | all Pass |
| Critical failure | blocks certification |
| Lab environment | ATM model, firmware, XFS manager, SP, Windows, ATM360 build all filled |
| Evidence | every Pass and Fail has all required kinds; files exist; SHA-256 unchanged |
| Pass or Fail | tester and time recorded; Fail has a defect reference; NotApplicable and Blocked have a written reason |
| Overall pass rate | at least 95% for Certified |
| Pilot | at least 5 ATMs, 14 days, at most 0.01 status mismatches and 0.05 false alerts per ATM-day, 0 missed real faults |

These numbers are proposed defaults, not industry standards. Change them in the JSON file before the first run.

```mermaid
stateDiagram-v2
  [*] --> NotCertified
  NotCertified --> Conditional: every mandatory case passes, environment and evidence clean
  Conditional --> Certified: pass rate at least 95 percent and pilot meets criteria
  Certified --> Conditional: pilot or pass rate regresses after a new SP or firmware
  Conditional --> NotCertified: mandatory case fails or evidence invalid
  Certified --> NotCertified: mandatory case fails or evidence invalid

```

## 6. Pilot validation
`pilot.json` records ATM count, start and end, status mismatches (ATM360 differs from what the ATM physically shows), false alerts and missed faults. Method: run the agent on at least five production ATMs of one hardware and SP combination for two weeks; each day an operator compares the ATM360 status to the ATM's own diagnostics for a sample, and every disagreement is logged as a mismatch. A real fault that ATM360 never showed is a missed fault. Without a pilot the best verdict is Conditional.

## 7. Using it
```
dotnet run --project src/Certification/ATM360.VendorCertification -- init --root vendor-lab
# ... run cases in the lab, edit vendor-lab/<V>/results.json ...
pwsh vendor-lab/scripts/collect-traces.ps1 -Vendor DN -Case DN-CR-003 -XfsTraceDir ... -AgentLogDir ...
vendor-lab/scripts/validate.sh --vendor DN --require conditional    # exit 0 / 1 / 2, usable as a pipeline gate
dotnet run --project src/Certification/ATM360.VendorCertification -- report --root vendor-lab
```
`report` writes `VendorCertificationReport.xlsx`, `dashboard/index.html` (one self-contained file, no scripts) and `summary.json`. `workbook` writes the blank `VendorCertificationWorkbook.xlsx` for labs that prefer a spreadsheet.

## 8. Deployment and rollback
This is a build and lab tool, not a runtime component: nothing is deployed to ATMs or servers, and there is no database change. Rollback is deleting the folder. Recorded results are plain files, so they are reviewable in source control and a bad entry is reverted with git.

## 9. Production validation checklist
- [ ] GEN-001 completed for each vendor and any constant fixes merged and re-tested
- [ ] Every mandatory case Pass for each device type fitted in the pilot estate
- [ ] `validate` exits 0 with `--require certified` for the vendor
- [ ] PN-004 evidence searched for PIN, key and track data
- [ ] Pilot meets criteria
- [ ] Barcode reader and camera gap list reviewed with the product owner

## 10. Verified and not verified
Verified: catalogue completeness and uniqueness, every mapping row against the real mapper, evaluator rules (blank, certified, conditional, blocked, scope, evidence, hash tamper, path escape, defect and reason rules), scaffold safety (never overwrites results), CLI exit codes, workbook sheets and row counts, dashboard has no scripts, committed `vendor-lab` files equal generated ones.
Not verified: any real vendor behaviour, the PowerShell scripts (no PowerShell here), opening the workbook in desktop Excel (read back with ClosedXML only).
