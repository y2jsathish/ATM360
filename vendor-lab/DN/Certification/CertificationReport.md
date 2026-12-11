# Certification report

Machine **ADB0XXXX**, tester **Administrator**, 2026-12-11 12:20 UTC.

**6 pass, 2 fail, 5 manual, 2 not applicable.**

These are observations from a read-only tool. They are not a certification verdict: the lab lead records each case in `vendor-lab/<vendor>/results.json` with the evidence the case requires, and `validate` and `report` produce the verdict.

| Case | Title | Outcome | Detail |
| --- | --- | --- | --- |
| GEN-001 | XFS constants match the vendor's SDK headers | Manual | Needs the vendor's xfs*.h headers to compare with XfsStatusCodes.cs. Attach the raw captures as supporting evidence. |
| GEN-002 | Vendor is recognised from the service provider description | Manual | No expected vendor was entered. Detected: Diebold Nixdorf (ProBase). |
| GEN-003 | Software versions are recorded | Fail | Blank: ATM model, Firmware, ATM360 build. ATM model: (blank); Firmware: (blank); XFS manager version: 1.12.0.2; Service provider version: 1.7.0.1, 1.8.0.3, 1.10.0.3, 1.2.0.1, 1.3.0.1, 1.9.0.3, 1.6.1.3, 1.5.0.2, 1.4.0.2, 1.6.0.4, 1.29.0.9, 1.6.0.1, 1.10.0.2, 1.4.0.1, 1.4.0.4, 1.15.0.2, 1.1.0.3, 1.10.0.1, 1.5.0.1, 1.18.0.1, 1.12.0.1, 1.4.00, 1.3.0.3, 1.6.0.2, 1.1.0.1, 1.11.0.1, 1.16.0.1, 1.8.0.2, 1.12.0.4, 1.1.0.2; Windows version: Microsoft Windows NT 10.0.19044.0; ATM360 build: (blank) |
| GEN-004 | XFS manager stopped and restarted | Manual | Needs the XFS manager service to be stopped on the ATM (an operational action this tool never takes). |
| GEN-005 | 24-hour soak with the ATM application running | Manual | Needs a 24-hour run alongside the ATM application. |
| GEN-006 | Monitoring does not disturb transactions | Manual | Needs 200 transactions run by the ATM application. The Explorer takes no part in transactions. |
| GEN-007 | Vendor extra status (lpszExtra) captured | Pass | Extra keys seen on: DN_SecDipCardRdr, DN_SecDipCardRdr_SAM1, DN_CdmRm4V. |
| CR-001 | Healthy reader with no card | Pass | DN_SecDipCardRdr_SAM1: state Online, signals (none). The case also needs the physical state to match what was reported; confirm by eye. |
| CD-001 | Baseline cassettes | Pass | DN_CdmRm4V: state Online, signals (none). The case also needs the physical state to match what was reported; confirm by eye. |
| PR-001 | Baseline with paper | Pass | DN_PtrRcpt: state Online, signals (none). The case also needs the physical state to match what was reported; confirm by eye. |
| PN-001 | Encryptor ready | Fail | Opened, but no status was read. |
| SI-001 | Baseline sensors and doors | Pass | DN_SystemCtrlInt: state Online, signals (none). The case also needs the physical state to match what was reported; confirm by eye. |
| DP-001 | Baseline acceptor | NotApplicable | No DEP logical service was opened. |
| BC-001 | Agent runs with the barcode reader present | Pass | Opened without error. (Whether the Agent keeps running with the device present is confirmed by the Agent log.) |
| CM-001 | Agent runs with the camera present | NotApplicable | No CAM logical service was opened. |
