# Final verdicts

Written 2026-12-11 at the end of the production-readiness gap-closing series (PRs #70 to #77). Based on files in the repository and the DN200V captures of 2026-12-11. Nothing in the series was compiled or run locally: there was no .NET SDK, Windows, PowerShell or WiX in the authoring environment. CI was the only check, and several items below are decided by things CI cannot do.

| Verdict area | Verdict |
|---|---|
| DN PILOT | **NOT READY** |
| NCR CERTIFICATION | **NOT READY** |
| HYOSUNG CERTIFICATION | **NOT READY** |
| PRODUCTION PACKAGING | **NOT READY** |
| MULTI-VENDOR EXPANSION | **NOT READY** |

## DN pilot: NOT READY

What is true: the Agent started on a real DN200V, the XFS manager loaded, 4 of 4 devices connected, real events reached the journal with none dropped.
What blocks the pilot:
1. Card reader decode shows an idle reader as jammed with a full retain bin (field findings 5.1). The Agent has the same decode, so it would raise false alerts.
2. The Agent ran about a minute. No 24-hour soak, no XFS manager restart, no 200-transaction interference test (GEN-004, 005, 006).
3. CIM and CDM disagree on the safe door; tamper unconfirmed.
4. Certification is 0 of 54, and the lab environment block is incomplete.
5. The MSI used for the pilot has never been built (see packaging).
Estimated to clear: about a week of lab time for items 1 to 4 (D1 to D6 in `MULTI-VENDOR-READINESS.md`) plus the packaging work, if the ATM is available.

## NCR certification: NOT READY
Profile tokens only. No NCR hardware has been touched. The documented risks (APTRA may be 64-bit only while the Explorer is x86) are unresolved. The next step is the Explorer run, not a certification.

## Hyosung certification: NOT READY
Same as NCR. MoniPlus may keep configuration outside the XFS registry keys that discovery reads. Unverified.

## Production packaging: NOT READY
Phase 19 scripts and the Agent-only MSI (WiX source, build, install, verify, rollback, uninstall) exist and have offline script tests in CI. But: the MSI has never been built, so the WiX source has not been compiled; nothing is signed; no install, upgrade or rollback has run on a real ATM; release layout integration and configuration generation are open (A1 to A5 in `AGENT-ONLY-MSI.md`). The .NET decision is made (stay on .NET 10) but `global.json` is not added, and the minimum Windows version of the target ATMs is unconfirmed.

## Multi-vendor expansion: NOT READY
Only DN has field evidence, and only partial. No second vendor has been tested. GRG and OKI have no assessment at all. Expansion should not start until DN is Validated.

## Closed in this series
- Main CI was red from compile errors and five test failures; fixed (#70 to #72, #75).
- M5 audit and completion docs (#71), device discovery command (#72).
- Event decoders and replay log, hardened message pump (#73); class event ids remain unverified and gated off.
- Agent-only MSI sources and scripts (#74).
- .NET platform decision and performance validation package (#75).
- Vendor matrix and production validation checklist (#76).
- Phase 20 roadmap and these verdicts (#77).

## Shortest path to a pilot
1. DN200V passive tests D1 to D3 (card reader, doors, environment block).
2. Fix the card reader decode in the DN profile if the evidence says so.
3. Build the MSI on a Windows build agent, sign it, rehearse install and rollback on a lab ATM.
4. 24-hour soak, manager restart, 200 transactions.
5. Pilot on 5 ATMs for 14 days.
