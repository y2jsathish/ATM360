# ATM360 Web portal: implementation completion report

Branch `claude/project-thread-vahkae`. Honest status: **the portal is built, builds clean, and passes 89 automated tests on Linux. It has not been run on Windows, against the real ATM360 API or database, against Entra ID, under load, or with real hardware.** Do not read "done" below as "validated in the lab".

## Status against the brief

| Brief item | Status |
|---|---|
| Separate project `ATM360.Web`; backend not rebuilt; WPF and agent untouched | Done. Only `ATM360.sln` (two project entries) and `Directory.Packages.props` (four package versions) changed outside new folders |
| Layout, 11-item navigation, global search and filters, notification, user menu, last refresh, live indicator, light/dark | Done (breadcrumbs and per-user saved preferences not done) |
| Fleet overview from API only; no fabricated data | Done; trend panels and exact severity split are "Not available" or labelled (G-01, G-02) |
| Fleet grid: server paging, filters, search, column chooser, CSV, auto and manual refresh | Done; sort by terminal id is server-side, other columns sort the current page and say so; active-alert and last-event columns omitted (G-03) |
| ATM detail with 9 sections and five DN200V device tiles | Done. Online is shown with alarm separately; classes the terminal did not report are flagged |
| SignalR: reconnect with backoff, state indicator, stale marking, dedupe, ordering, timestamp validation, reload after reconnect | Done and integration-tested against a stub hub |
| Hardware device page | Per-ATM only (G-09); vendor-neutral classes with XFS codes, vendor detail kept separate |
| Cash: CDM and CIM, never synthetic, "Not available", source labels, contract ready for CIM publishing | Done; replay/test cannot be distinguished by the cash APIs (G-08) |
| Alert console: list, filters, detail, audit history, acknowledge, resolve, reopen, unsuppress, live updates | Done; assignment and comments not available (G-05); suppress left to WPF |
| Events viewer with filters, cursor paging, export, replay marker | Done per ATM (G-04); quarantine not exposed (G-06) |
| Analytics and reports with documented formulas, CSV | Done for availability, MTBF, MTTR, recurring faults, cash outlook; arbitrary date ranges, alert/connectivity/cash trend series not available (G-01, G-07) |
| Entra OIDC with PKCE, roles mapped to existing roles, DEV token isolated, no silent fallback | Implemented and guarded by tests; **Entra not exercised** |
| Administration and RBAC | Read-only identity, role mapping, config (G-10) |
| Performance and scalability evidence | **Not produced** |
| DEV package with install, verify, rollback, README, checklist | Package built (`ATM360-Web-DEV.zip`, 4.2 MB, framework-dependent win-x64); **scripts never executed** |

## Deliverables

1. Architecture assessment: `docs/web/01-ARCHITECTURE-ASSESSMENT.md`
2. API capability matrix: `02-API-CAPABILITY-MATRIX.md`; gaps `03-API-GAPS.md`; metrics `04-METRICS.md`
3. Source: `src/Web/ATM360.Web`; reusable components in `Components/Shared` (`StatusChip`, `DeviceTiles`, `CashPanel`, `AlertTable`, `EventTable`, `DistributionChart`, `LineChart`, `ApiBanner`, `LiveIndicator`, `PageBase`)
4. Tests: `tests/ATM360.Web.Tests`; report `06-TEST-REPORT.md`
5. Security review: `05-SECURITY-REVIEW.md`
6. Package and instructions: `deploy/web-dev`, `ATM360-Web-DEV.zip` in the project files

## Decisions you may want to revisit

* **BFF pattern.** Tokens live on the server; the browser holds only a session cookie. Cost: a restart signs everyone out, one node only.
* **Reference of `ATM.Api.Contracts`** instead of generated clients: zero drift, but the portal must be rebuilt when contracts change.
* **MudBlazor 9.16** for the component set; charts are hand-written SVG components.
* **Roles:** no new roles. "Support Engineer" cannot be distinguished from "Monitoring Operator" until the API has a role for it.
* **Port 5003** is used as proposed; the installer checks it is free and refuses 5001/5002.

## Known limitations

1. Entra access tokens are not refreshed; users re-sign-in when the token expires.
2. DEV tokens expire; the lab service needs a fresh token file (re-run the installer).
3. Scoped (region or vendor) users get polling instead of live pushes (G-11).
4. No heartbeat or health-change push exists in the API; those values refresh by poll or on status change (G-12).
5. Real CIM snapshot publishing is still absent from Agent 0.3.x; CIM views stay "Not available".
6. Windows replay testing remains pending, as before.
7. Load and capacity numbers are unknown. 100, 1,000, 5,000 and 10,000 ATM scenarios must be run with `tools/ATM360.LiveLoad` against a populated database before any capacity statement is made.

## Approvals requested or pending

* None of the "stop and ask" items was triggered: no schema change, no authentication-architecture change on the API, no breaking API change, no production deployment, nothing destructive.
* Needs your decision before follow-ups: G-05 (alert assignment and comments need schema and alert-engine review), G-03/G-04/G-07 (additive API read endpoints).

## Next steps I recommend

1. Run `-DryRun` then the install on a throw-away Windows VM, then on the lab server; fill the checklist.
2. Mint a fresh DEV token and verify against the live lab (five devices, live indicator, silent/disconnect behaviour).
3. Approve the additive endpoints G-01 to G-04 and G-07 to unlock real trend charts and fleet-wide events.
4. Plan load runs for 100 to 10,000 ATMs.
