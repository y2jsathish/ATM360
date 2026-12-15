# ATM360 Agent 0.3.0 release notes (CIM fix)

Version rule: the CI pipeline builds `0.3.0-ci.<run number>` (`ATM360-agent-0.3.0-ci.<run>-win-x86.msi`). It is newer than the field-tested `0.1.0-ci.2`, so it upgrades it, and than `0.2.0-ci.10` (installer remediation). Neither earlier artifact is touched. Agent-only: no Fleet, Remote Operations or transaction functionality.

## Changes
- New device class `CashAcceptor`: a CIM service is read with the CIM status category only.
- `InvalidCategory` / `UnsupportedCategory` no longer cause retries and session rebuilds. The device is reported `Misconfigured` with an actionable reason and retried every 5 minutes on the same session.
- Heartbeat `Diagnostics.FailedDeviceReasons` and the health text now carry the exact per-device reason.
- A recycler whose CIM half rejects the category still reports its dispenser side.
- `--discover-devices` offers `CIM` services as `CashAcceptor`.
- DN-LAB template and installation guide corrected (CIM is `CashAcceptor`).

## Contents of the deployment ZIP
Agent MSI, `SHA256SUMS.txt`, installer, rollback and verify scripts, the six lab configuration templates, release notes and the DN200V retest checklist (the CI builds this as the `agent-msi` artifact).

## Upgrade and rollback
See `CIM-DN200V-RETEST-PLAN.md`. Rollback is `Rollback-Atm360AgentOnly.ps1`, which restores the previous MSI and configuration.

## Known limits
- Not tested on a DN200V. Mock tests do not prove DN compatibility.
- CIM cash units, counts and events are not implemented (constants and structures not available).
- `WFS_INF_CIM_STATUS` = 1301 and the status layout follow the CEN/XFS 3.x numbering and are unverified against the DN headers.
- Scripts are unsigned unless built through the signing release workflow.

## CI evidence
`agent-msi` run 49461047386 and `ci` run 49461046572 on head `ff0ce93` succeeded on GitHub Windows runners (no XFS, no DN hardware): .NET build and tests, offline installer tests, Windows installer, upgrade (0.1.0 to 0.3.0), downgrade refusal, rollback and uninstall tests, and the signing tests. The package is the `agent-msi` artifact, `ATM360-agent-0.3.0-ci.<run>-win-x86.msi`.
