# ATM360 Web portal: completion report, 0.2.0-dev (enhancement phase)

This is a controlled-DEV deliverable. It is **not** production-ready and nothing in it has been deployed to the lab.

## What was delivered
| Area | Result | Evidence level |
|---|---|---|
| Fleet devices (G-09) | `GET /devices` + Devices page: filters, server sort and paging, CSV, state and alarm separate, raw XFS code, open alerts | API compiles; page component-tested; endpoint SQL tests written, **not run** |
| Fleet events (G-04) | `GET /events` (stable cursor with ATM id, origin live/replayed, scope) + Events page, live push, CSV | same |
| Quarantine (G-06) | `GET /ingest/quarantine` (Supervisor, read-only) + page | same; **blocked in the lab until a database permission is approved** |
| Fleet grid (G-03) | server-side sort (allow-list), `activeAlerts`, optional `lastEventUtc`, header sort in the portal | sort/cursor rules unit-tested; SQL tests not run |
| Heartbeat and health push (G-12) | hub `HeartbeatSeen`, `HealthChanged` via an optional sink on the health engine; portal updates Fleet and ATM detail rows, drops duplicates and stale messages | notifier and guard unit-tested; **not seen end to end against a real hub and database** |
| Analytics (G-01, G-02, G-07) | `alertsBySeverity`, `/fleet/trends`, `/analytics/fault-trend`, reliability `from/to/vendor`, Analytics page with custom period and CSV, Overview 24 h trend | calculators and windows unit-tested; endpoints not run on SQL |
| Alert workflow (G-05) | **design only**, schema change needs approval | 08-ALERT-WORKFLOW-DESIGN.md |
| Cash provenance and real CIM (G-08) | **design only**, schema change needs approval; agent not touched | 09-CIM-AND-CASH-PROVENANCE-PLAN.md |
| Load and scalability | plan only, **no test run, no capacity claim** | 10-LOAD-TEST-PLAN.md |
| Security | review addendum; Entra, token renewal, multi-node not done | 05-SECURITY-REVIEW.md |
| Deployment | `Verify-ATM360WebIIS.ps1` (read-only), updated installer with `-AdditionalHost`, package rebuilt | scripts parse-checked on Linux; **none executed on Windows** |

## What was not done (and why)
- **Not run on Windows or on the DN200V lab.** No Windows validation, IIS recycle test, or live reconnect test was performed by me; the Verify script and the manual list in README-INSTALL.md are how you do it.
- **No real-API or SQL tests.** The environment has no SQL Server (no Docker daemon). 127 API tests and the 7 new SQL tests are skipped, not passed.
- **Entra sign-in, token renewal, penetration testing, accessibility audit, load tests:** not done.
- **UI polish items not done:** breadcrumbs, saved filters, saved column preferences, configurable refresh interval controls, tablet-specific layout. Existing light/dark themes and navigation are preserved. These were left behind the monitoring-correctness work on purpose.
- **G-10 (administration API) and G-11 (scoped users on the fleet hub group):** unchanged.
- **Real CIM publishing** is a plan, not code.

## Decisions and approvals needed from you
1. **Quarantine permission:** `GRANT SELECT ON evt.QuarantinedEvents TO atm360_api` (script in `db/optional/`). Without it the page shows a clear 503 message.
2. **Alert workflow schema (G-05)** and **cash provenance schema (G-08):** approve or amend the designs.
3. **When to update ATM360.Api** in the lab. The portal degrades with explicit "API older than portal" messages until then.

## Compatibility
- Existing agent, SQL schema, ports 5001/5002, services, certificates: untouched.
- API changes are additive. OpenAPI snapshot diff: additions only. The WPF client's 52 tests pass against the changed contracts; the WPF UI itself was not run.
- Behavioural change worth knowing: `AtmSummaryDto` and `FleetSummaryDto` gained optional trailing properties; `HealthProcessor` gained an optional sink parameter (defaults to none).

## Known limitations
Connectivity trend assumes an ATM that changed state in the window was in that change's previous state from the window start; ATMs without recorded state are counted as NoHistory. `lastEventUtc` is bounded to the default event window and opt-in. `HeartbeatSeen` fan-out at large fleet sizes is unmeasured. Access tokens are not renewed. Session cache is in memory (single node). DEV token mode gives every visitor the token's identity.

## Where everything is
Source: `src/Server/ATM360.Api/Endpoints/FleetMonitoringEndpoints.cs`, `TrendCalculators.cs`, `QueryRules.cs`, `Services/HubHealthSink.cs`, `src/Web/ATM360.Web/Components/Pages/*`. Tests: `tests/ATM.Api.Tests/FleetMonitoringTests.cs`, `tests/ATM360.Web.Tests/MonitoringTests.cs`. Docs: `docs/web/`. Package: `ATM360-Web-DEV.zip`.
