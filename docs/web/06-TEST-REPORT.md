# Test report: agent CIM publishing addendum, read this first

`tests/ATM.Agent.Tests`: **204 passed, 0 failed** (8 new: mapping, drop rules, flags off by default, interval, sender behaviour, HTTP path and body). `tests/ATM.Api.Tests` 275 passed, 133 skipped (SQL). **Not run:** the XFS simulator, the real DN200V, the agent installer. Linux container only.

---

# Test report: 0.4.0-dev addendum (G-08 cash provenance), read this first

Linux container, .NET SDK 10.0.116. Not Windows, not the lab, not SQL Server.

| Suite | Result |
|---|---|
| `tests/ATM360.Web.Tests` | **121 passed, 0 failed** (source chip per value, no chip and an honest caption when the API sends no source) |
| `tests/ATM.Api.Tests` | **275 passed, 0 failed, 133 skipped** (SQL-backed). New executed tests: source parsing and the Test allow-list, the source lookups translated to SQL offline. **2 new SQL-backed endpoint tests were skipped, not passed.** |
| `db/34_CashProvenance.sql`, `Rollback_34_CashProvenance.sql` | **never executed**; the two procedure bodies in the script were generated from the current text of `14_Analytics.sql` and `31_CashAcceptorUnits.sql` with the Source lines added and have not been compiled by SQL Server |

---

# Test report: 0.3.0-dev addendum (G-05 alert workflow), read this first

Linux container, .NET SDK 10.0.116. Not Windows, not the lab, not SQL Server.

| Suite | Result |
|---|---|
| `tests/ATM360.Web.Tests` | **117 passed, 0 failed** (assignment/age columns, comments rendered as encoded plain text, "Assign to me" sends `@me` with the ETag, missing-database message, client calls) |
| `tests/ATM.Api.Tests` | **264 passed, 0 failed, 131 skipped** (SQL-backed, `ATM360_TEST_SQL` unset). New executed tests: input rules, role rule for assigning, age calculation, assignee query translated to SQL offline. **4 new SQL-backed endpoint tests were skipped, not passed.** |
| `tests/ATM.Dashboard.Tests` | 52 passed (WPF client against the extended `AlertDto`; WPF UI not run) |
| `tests/ATM.Alerting.Tests` | 58 passed, 28 skipped (SQL) |
| `deploy/database/tests/Test-DatabasePackage.ps1` | all PASS after the manifest and expected order were extended to script 33 |
| `db/33_AlertWorkflow.sql`, `Rollback_33_AlertWorkflow.sql` | **never executed** |

---

# Test report: update for 0.2.0-dev (read this section first)

Executed in a Linux container (.NET SDK 10.0.116, PowerShell 7.7.1), not on Windows, not against the real lab, not against SQL Server.

| Suite | Result | Level |
|---|---|---|
| `tests/ATM360.Web.Tests` | **111 passed, 0 failed, 0 skipped** (89 before this phase) | unit, bUnit component, stub-API integration, real-host integration |
| `tests/ATM.Api.Tests` | **226 passed, 0 failed, 127 skipped** | pure logic executed; every SQL-backed test **skipped** because `ATM360_TEST_SQL` is not set |
| `tests/ATM.Health.Tests` | 59 passed, 0 failed, 20 skipped (SQL) | regression for the health engine change |
| `tests/ATM.Analytics.Tests` | 29 passed, 0 failed | regression for the analytics endpoint change |
| `tests/ATM360.StatusProjection.Tests` | 41 passed, 0 failed | regression |
| `tests/ATM.Dashboard.Tests` | 52 passed, 0 failed | WPF dashboard's API client and view models against the changed contracts (the WPF UI itself was not run) |
| Deploy scripts | all 8 `.ps1` files parse without errors (PowerShell 7 parser) | **syntax only**; no script was executed on Windows |
| `Build-WebDevPackage.ps1` | executed once on Linux: Release build, 110 tests (at that time), publish, zip | build tooling only |

## New tests in this phase
- **Web (22 new):** heartbeat/health ordering and future-time rejection; API client routes and filters for devices, events, quarantine, trends; 503 on quarantine is a failure not an empty list; Devices page shows five DN200V devices with State and Alarm separately and the raw XFS code; header click requests server-side sort and flips direction; device with no reported state says "Not reported"; Fleet header sort goes to the server; pushed health and heartbeat update the visible row without a reload; fleet events load with no terminal and mark Replay; a live push is added once; Quarantine shows rows, says read-only, never presents a failure as an empty quarantine; Analytics shows API trends, says "Not available" without them; Overview prefers server severity counts; an older API gives a clear "API older than portal" message.
- **API, pure (25 new, executed):** sort allow-list and direction, fleet cursor round trip and rejection of garbage and per-ATM cursors, origin filter, trend sampling rules (state at an instant, NoHistory never counted as Connected, end exclusive, bucket start), analytics window rules (default unchanged, custom, reversed, empty, too long, future), hub notifier sends `HeartbeatSeen`/`HealthChanged` to exactly the status-change groups and never to alert channels, heartbeat payload carries only four fields.
- **API, SQL-backed (7, written, NOT executed):** devices paging and state/alarm columns, devices never cross region scope, bad sort/filter is 400, ATM sort across pages, active alert count, fleet event cursor/origin validation, quarantine role (401/403). They run when `ATM360_TEST_SQL` points at a database deployed from `db/*.sql`.
- **OpenAPI contract snapshot** regenerated twice; the diff is additions only (no removed or changed line).

## Test levels, stated plainly
| Level | Covered in this phase |
|---|---|
| Unit-tested | yes |
| Component-tested (bUnit) | yes |
| Stub-integration-tested (HTTP, SignalR against a stub) | partly (existing suites; the new endpoints are only exercised by the API client over a fake handler) |
| **Real API-tested** | **no** (needs SQL Server) |
| **Windows-tested** | **no** |
| **Real-hardware-tested** | **no** (the earlier lab screenshot showed the portal Overview with live data; that is one observation, not a test run) |
| Accessibility | no audit; sort headers are real buttons with names and focus styles |
| Performance | no (10-LOAD-TEST-PLAN.md) |
| IIS deployment and rollback scripts | no (written and syntax-checked only) |

# ATM360.Web test report

Run on: Linux container (Ubuntu 24.04, .NET SDK 10.0.116 from the distribution package). Command: `dotnet test tests/ATM360.Web.Tests`. Result at the time of writing: **89 passed, 0 failed, 0 skipped**, run twice with the same result. Nothing below was run on Windows, against the real ATM360.Api, against SQL Server, against Entra ID or on real hardware.

## Evidence levels used in this report

* **Unit-tested**: pure logic, no I/O.
* **Component-tested**: Razor component rendered in bUnit with a fake API and fake live feed.
* **Integration-tested (stub)**: real HTTP / real SignalR / real ASP.NET host in-process, but the API is a **stub** (`Support/StubApiServer.cs`) that speaks the real contract types. This proves the portal's client behaviour; it does not prove the server's.
* **Windows-tested**, **real-hardware-tested**, **tested against real ATM360.Api**: **none**.

## What the 89 tests cover

| Area | Tests | Level |
|---|---|---|
| Live guard: duplicates, out-of-order, implausible timestamps, bounded memory, reset after reconnect | 6 | Unit |
| Reconnect backoff schedule | 1 | Unit |
| Configuration guards: DevToken refused outside Development, https-only API URL, Entra settings | 5 | Unit |
| Return-URL validation, session cache, role ranking, unvalidated JWT reader, token expiry | 11 | Unit |
| CSV escaping and formula neutralisation | 8 | Unit |
| Device-class mapping; "Online is not proof of no alarm" wording | 7 | Unit |
| API client: query building, bearer header, no token, expired token, status classification, network failure, cancellation, alert If-Match | 14 | Unit (fake handler) |
| Overview: shows API numbers, trends "Not available", first-load outage, outage after good load keeps data marked stale, 401 offers sign-in, reload after live reconnect | 6 | Component |
| Device tiles: five DN200V devices, missing class flagged, Online + Raised shows both, no status | 4 | Component |
| Cash panel: CIM missing = "Not available", real CIM values with n/a for unreported, API failure is a warning | 3 | Component |
| ATM detail: five devices and group join, not found, status push reloads only for this ATM, live events appended without reload | 4 | Component |
| Fleet grid: rows, server paging text, pushed status updates the row without a call, failure keeps rows | 3 | Component |
| API client over HTTP: contract round trip, 401, database outage (503) and readiness, API down, cancellation | 5 | Integration (stub) |
| SignalR: token sent, fleet joined, push received once despite duplicate and late message; ATM group isolation; **reconnect after server restart rejoins groups and requests reload**; offline start then connect | 4 | Integration (stub) |
| Portal host: anonymous redirect, healthz and headers, DEV login cookie attributes and no token in cookie, DEV login without or with expired token refused, DevToken cannot start in Production, Entra never signs in locally, logout needs antiforgery | 8 | Integration (real host) |

Mapping to your 16 scenarios: 1 login (DEV path only; Entra **not tested**), 2 unauthorized rejected (yes), 3 overview loads (component), 4 list loads (component), 5 details load (component), 6 five DN200V devices (component), 7 heartbeats update (**partial**: `LastSeenUtc` refreshes on poll and status push; no heartbeat push exists, G-12), 8 connectivity changes update (component + SignalR stub), 9 alerts appear (SignalR delivery of `AlertChanged` is wired and the page handler is exercised only indirectly; **no dedicated alert-page test**), 10 SignalR reconnects (integration stub), 11 API outage (yes), 12 database outage (stub 503 and readiness only; **not against a real database outage**), 13 missing CIM (component), 14 pagination (server-side paging asserted in the component and API client; **no 10,000-ATM test**), 15 deployment succeeds (**not run: needs Windows**), 16 rollback succeeds (**not run: needs Windows**).

## Browser smoke (headless Chromium, once, manual)

The portal was started on Linux over HTTPS in DevToken mode against a small HTTPS stub API (own CA trusted through `Portal:Api:TrustedCaFile`). Playwright loaded `/`, `/fleet` and `/atms/DN200V-LAB01`: KPI tiles, fleet rows, five device tiles and the "Online with alarm Raised" text rendered; the browser console had no errors. The live indicator correctly showed **Offline** because that stub has no SignalR hub. This is a one-off check, not an automated suite.

## Not done, and why

| Item | Status |
|---|---|
| Performance and load tests (100 to 10,000 ATMs, concurrent users, memory, SignalR fan-out, query timings) | **Not run.** Needs the real API and a SQL Server dataset; the repo's `tools/ATM360.LiveLoad` is the right generator. No scalability claim is made. The design choices that bear on it (server-side paging, no full-fleet load, request cancellation, incremental row updates) are verified functionally only. |
| Real ATM360.Api integration | Not run (the API's own integration tests need `ATM360_TEST_SQL`). |
| Windows install, upgrade, rollback | Scripts written, **never executed**. |
| Entra sign-in | Not run. |
| Accessibility audit (contrast, keyboard) | Not run. Labels and ARIA names were added by hand; colour is never the only status signal. |
