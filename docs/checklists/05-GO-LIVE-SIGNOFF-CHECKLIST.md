# Go-live signoff

One page for the people who approve production. Each line needs a name and a date; nothing is pre-approved.

How to read the marks: **[x]** is verified in this repository (the evidence column names the test or file). **[ ]** is open: it needs a lab, a customer system or a person's decision, and nobody has done it.

## Gates

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Production readiness checklist complete or exceptions accepted in writing | Name / date: |
| [ ] | Vendor readiness: every vendor in the first wave is Certified, or Conditional with accepted conditions | Name / date: |
| [ ] | Large-scale checklist: load and failover tests passed on production-like hardware | Name / date: |
| [ ] | Restore tested; rollback plan for server and agent rehearsed | Name / date: |
| [ ] | Security review closed | Name / date: |
| [ ] | Operations trained; guide reviewed; on-call confirmed | Name / date: |

## Open decisions that must be recorded

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Critical-device rule default: tiered (one critical device down is Degraded, two or more Out Of Service) | Confirmed by the project owner on 2026-12-10 |
| [ ] | Backplane choice for production | Name / date: |
| [ ] | Acceptance thresholds for vendor certification and pilot | Name / date: |
| [ ] | Acceptance of unmonitored devices (barcode reader, camera) and partial deposit support | Name / date: |

## Signatures

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Project owner | Name / date: |
| [ ] | Operations lead | Name / date: |
| [ ] | Security | Name / date: |
| [ ] | Database owner | Name / date: |
| [ ] | Business owner | Name / date: |
