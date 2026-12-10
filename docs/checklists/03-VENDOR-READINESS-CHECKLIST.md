# Vendor readiness checklist

Repeat per vendor (DN, NCR, Hyosung, GRG, OKI). The certification tool in `vendor-lab/` records and judges the evidence; it does not replace the lab.

How to read the marks: **[x]** is verified in this repository (the evidence column names the test or file). **[ ]** is open: it needs a lab, a customer system or a person's decision, and nobody has done it.

## Per vendor, before the lab

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Lab ATM of the pilot hardware model with the production SP and firmware | Owner: vendor liaison |
| [ ] | `vendor-lab/<V>/results.json` environment block filled in (model, firmware, XFS manager, SP, Windows, ATM360 build) | Certification tool |
| [ ] | `devicesInScope` lists only the devices fitted | Certification tool |
| [ ] | Vendor SDK headers obtained for case GEN-001 | Owner: vendor liaison |

## Lab execution

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | GEN-001: every constant in `XfsStatusCodes.cs` checked against the vendor headers; differences fixed and re-tested | Mandatory, Critical. Constants were written without the headers |
| [ ] | All mandatory cases Pass for each fitted device type (44 mandatory cases per vendor) | `validate --vendor <V> --require conditional` |
| [ ] | PN-004: traces and logs searched for PIN, key and track data | Mandatory, Critical |
| [ ] | Every Pass and Fail has all required evidence kinds with hashes recorded | `add-evidence` and `validate` |
| [ ] | Vendor extras (lpszExtra) captured and rule proposals raised | GEN-007 |

## Pilot

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | At least 5 ATMs for 14 days on one hardware and SP combination | `pilot.json` |
| [ ] | At most 0.01 status mismatches and 0.05 false alerts per ATM-day; no missed real fault | Defaults in `acceptance-criteria.json`; agree them first |
| [ ] | Verdict Certified (or Conditional with named conditions accepted in writing) | `report` output |

## Known product gaps to accept or fix

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Barcode reader and camera are not monitored (only non-interference is certified) | Product decision |
| [ ] | Stand-alone deposit module has no device class of its own (read through the CIM translator) | Product decision |
| [ ] | No dedicated power or temperature signal (UPS and heat map to a vendor warning) | Product decision |
