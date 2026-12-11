# Fleet management: operational guide (Phase 18)

For the people who run the fleet records day to day. Not verified against real operations.

## Daily

- **Fleet health page / `GET /fleet/health`:** availability, longest outages. Availability leaves out maintenance, unknown, no-status and unlinked assets and says how many. A large "not linked" number means reconciliation is behind.
- **Reconciliation:** `GET /fleet/reconciliation` shows monitored terminals with no asset and mismatches. Apply only exact matches with `POST .../apply`.
- **Certificate expiry:** the expiry report lists certificates by days left. Renewals are tracked, never done, by fleet.

## Weekly

- Compliance page: score, failed controls, worst findings. Controls shown as "not checked" mean a module is off, not that they passed.
- Firmware drift: assets away from their baseline.
- Capacity page: units due and not planned (positive gap) per quarter and bank.
- Review open exceptions and their end dates.

## Changes, releases, provisioning

- **Change request:** raise, get a second person's approval, check freeze windows, complete. The approver cannot be the requester.
- **Release plan:** waves of assets; a wave cannot start in a freeze window. Fleet records the plan. Anything done *to* a terminal still goes through Remote Operations with its own approvals.
- **Provisioning and decommissioning cases:** steps are checked off by people. Decommissioning marks the asset retired in the register only; it never touches the terminal.

## Reports

- Run from the Reports page (Supervisor) or `POST /fleet/reports/{id}/run`. Schedules (Administrator) keep output in the database; fetch it with `GET .../runs/{id}/content`. Review schedules when people change role: a schedule keeps the scope its creator had.
- Watch for "truncated". Narrow by bank rather than raising limits.

## Jobs and health

| Job | Interval setting | If it stops |
|---|---|---|
| Inventory sync | `Inventory:SyncInterval` | Inventory ages; compliance control INV goes stale |
| Compliance snapshot | `Compliance:SnapshotInterval` | No trend |
| Health snapshot | `Capacity:SnapshotInterval` | No trend |
| Report scheduler | `Reporting:SchedulerInterval` | Scheduled reports do not run; no catch-up burst afterwards |

Failures are logged and shown in run status. Check logs for the job name.

## Support questions

- "I see nothing": missing bank/region/vendor claim.
- "Page says not switched on": module off, or user outside scope.
- "Cannot approve": same person raised it, or role below Administrator.
- "Cannot do X to the ATM": by design. Use Remote Operations (Phase 17).
