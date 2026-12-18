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
