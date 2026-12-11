# GO / NO-GO: multi-vendor expansion (Phase 15D)

Scores are the architect's judgement from the source read in this phase, 0 to 100, with the reason for each. They are not measured metrics.

| Dimension | Score | Reason |
|---|---|---|
| Architecture | 72 | Layering is sound (contracts, native, core, events, translators, adapters). The shared platform now exists and is tested. Three vendor-detection paths remain (Explorer now shared, `ATM.Devices.Vendors` token list, per-session `Matches`). |
| Code quality | 80 | Warnings are errors, analyzers on, 150 translator, 68 core, 86 + 10 Explorer, 31 platform, 32 certification tests pass. Windows-only pump tests not run in Linux CI. |
| Vendor neutrality | 52 | One vendor has field data. Defaults in `XfsOptions` and `ToDword` are wrong for DN. Two DN branches in translators. NCR, Hyosung, GRG, OKI are untested. |
| Reuse | 62 | Explorer shares discovery, negotiation and profiles through `XFS.Platform` and already shared the XFS libraries and translators. The Agent does not use the platform yet, so the DN fixes exist in one consumer only. |
| Technical debt | 58 (higher is better) | 22 audited assumptions, 6 high and all in the Agent path; certification rules still static; registry scan not shared. |

## Readiness per vendor

| Vendor | Verdict | Condition |
|---|---|---|
| DN | Explorer: READY. Agent: NOT READY | Agent needs M5 (A2 to A5, A7) |
| NCR | READY for Explorer certification run, NOT READY for Agent | T1 to T9 on a real machine |
| Hyosung | same as NCR | same |
| GRG | NOT READY: not even an Explorer run planned | profile has tokens only; use the NCR/Hyosung plan |
| OKI | NOT READY | same |

## Gates before "READY"

1. M5 done and the Agent passes on the DN200V: 11 of 11 services open, safe door events received, card reader polled.
2. M4 and M8 done: one token list, no vendor test in translators.
3. NCR run (T1 to T9) committed under `vendor-lab/NCR/`, profile confirmed or corrected.
4. Hyosung run committed the same way.
5. Certification rule extraction (C1 to C3) so the evaluator can differ per vendor.
6. A source-scan compliance test blocks new vendor branches in business logic.

Estimated effort for gates 1, 2, 5, 6: about 14 engineering days plus machine time for 3 and 4.

## Final verdict

**NOT READY FOR MULTI-VENDOR EXPANSION.**

What is ready: the shared platform, the Explorer on it, and a read-only way to collect NCR and Hyosung evidence. What blocks: the Agent still carries the DN-incompatible defaults, and nothing is known about the other four vendors. The next action that moves this to READY is the NCR and Hyosung Explorer runs plus the Agent migration M5 with your go-ahead.
