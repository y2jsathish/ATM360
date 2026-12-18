# ATM360 Web portal: Phase 1 architecture assessment

Scope: inspection of `y2jsathish/ATM360` at commit `6811fd6` (main) before any web code was written. Everything below was read from source in this repository; nothing was run against the lab server (DESKTOP-8FPJU0L), which this environment cannot reach.

## 1. Existing architecture

| Component | Where | What the portal relies on |
|---|---|---|
| ATM360.Api (UserSite, port 5002) | `src/Server/ATM360.Api` | Minimal-API REST under `/api/v1`, SignalR hub `/hubs/dashboard`, `/health/live`, `/health/ready`, OpenAPI at `docs/api/openapi.v1.json` (30 operations in the published document: 20 GET, 10 POST, 5 of them agent ingest; remote-operations and fleet-management endpoints are registered by feature flags and are not in that document). |
| Contracts | `src/Server/ATM.Api.Contracts` | Plain records (`AtmSummaryDto`, `AlertDto`, `EventDto`, `FleetSummaryDto`, ...) and `RefNames`. **The portal references this project directly**, so DTOs are never copied or re-declared. |
| Status projection / alerting / health | `src/Status`, `src/Alerting`, `src/Health` | Server-side. The portal never derives connectivity, health or alert state. |
| Analytics | `src/Analytics` | Reliability (availability, MTBF, MTTR), recurring faults, cash outlook and forecasts, served by `/analytics/*`. |
| SQL Server | `db/*.sql` | Reached only by the API. The portal has no connection string. |
| WPF dashboard | `src/Dashboard` | Stays as is. Not modified by this work. |

Target framework and conventions the portal follows: `net10.0`, nullable, warnings as errors, central package versions (`Directory.Packages.props`), Serilog file logging as in the API, xUnit.

## 2. REST endpoint inventory (user-facing, read side)

See `02-API-CAPABILITY-MATRIX.md` for the page-by-page mapping. Summary: the 15 user-facing GET and 5 alert POST operations in the OpenAPI document are the ones the portal uses (not all of them: see the matrix); all sit behind `Policies.Viewer` unless noted, are scoped per caller (region, vendor, "all") through `ScopeContext`, and are rate limited per user (600 per minute by default). Ingest endpoints (`/ingest/*`) are agent-only (mutual TLS) and are not used.

## 3. SignalR hub inventory

Hub `DashboardHub` at `/hubs/dashboard`, `[Authorize(Policy = Viewer)]`, JWT bearer; the token may arrive as `access_token` query value on `/hubs` paths.

| Direction | Name | Notes |
|---|---|---|
| Client to server | `JoinFleet` | Only for unrestricted scope; otherwise `HubException`. The portal falls back to polling. |
| | `JoinVendor`, `JoinRegion`, `JoinRegionVendor`, `JoinAlertChannel` | Scope-checked. Not used by the first portal release (see gap G-11). |
| | `JoinAtm(terminalId)`, `Leave(group)` | Used on the ATM detail page. |
| Server to client | `AlertChanged(AlertDto)` | Alert opened, acknowledged, resolved, etc. |
| | `EventsAccepted(List<EventDto>)` | New hardware/agent events for joined groups. |
| | `AtmStatusChanged(AtmStatusChangedDto)` | Emitted when the status projection engine commits a transition. |
| | `CommandChanged(CommandDto)` | Remote operations; **not used**, the portal sends no commands. |

Heartbeat pushes: there is no dedicated heartbeat message. "Last heartbeat" shown by the portal is `LastSeenUtc` from REST, refreshed on `AtmStatusChanged` and on the poll interval. Health-score changes arrive as the `Health` field of `AtmStatusChanged` only when a status transition happens (gap G-12).

## 4. Authentication compatibility

* API: JWT bearer. Production = Entra via `Api:Auth:Authority` and `Audience` (`atm360-api`); DEV = HS256 `DevelopmentSigningKey`, validation of issuer and audience off. Roles come from the `roles` claim; scope from `atm360_region`, `atm360_vendor`, `atm360_scope_all`.
* Roles that already exist: **Viewer, Operator, Supervisor, Administrator, Auditor** (`Security.cs`, ranked 1/2/3/4/1). The requested business roles map onto them without adding any (Administrator = Administrator, Operations Manager = Supervisor, Monitoring Operator and Support Engineer = Operator, Read-Only Viewer = Viewer; Auditor is kept). **There is no separate Support Engineer role in the API.** Splitting it from Monitoring Operator needs an API change and is not done here.
* Compatibility result: a browser cannot hold a bearer token safely and the API has no cookie scheme. The portal therefore uses a **server-side (backend-for-frontend) pattern**: the user signs in to the portal with Entra (authorization code + PKCE); the portal keeps the resulting API access token in server memory keyed by a random session id; the browser only gets an HttpOnly `__Host-` cookie with that id. Each Blazor circuit calls the API and hub with the user's own token, so the API's scope and role checks apply unchanged. No API authentication change was needed.
* Entra app registration needs: a web app (confidential client) with redirect `https://<host>:5003/signin-oidc`, an exposed API scope for the ATM360 API, and app roles named exactly as above. These are tenant tasks and were not performed.

## 5. WPF feature inventory (parity reference)

Views in `src/Dashboard/ATM360.Dashboard/Views`: Fleet, ATM list, ATM detail, Alerts, Cash, Operations (remote operations), Operations analytics, Fleet capacity, compliance, health, reports. The portal covers the read-only monitoring subset (fleet, list, detail, alerts incl. ack/resolve, cash, analytics) and intentionally leaves **remote operations, firmware, certificates, compliance and provisioning** to the WPF dashboard: those are command surfaces, outside this brief.

## 6. Missing backend capabilities

Documented as G-01 to G-12 in `03-API-GAPS.md` with a proposed compatible extension for each. None was implemented; none blocks the pages, each is shown in the UI as "Not available" rather than approximated.

## 7. Recommended and implemented Blazor architecture

* .NET 10 Blazor Web App, interactive server render mode, prerender off (so no token is ever serialised into HTML).
* MudBlazor 9.16 (net10 compatible; MIT). No CDN assets: fonts are system fonts, icons are embedded SVG, so the portal works on an isolated bank network. Charts: two small dependency-free SVG components (`DistributionChart`, `LineChart`), chosen over MudBlazor's generic chart API for accessibility (labels and counts always printed) and zero extra packages.
* Layers: `Services/Api` (typed client, result type, no UI), `Services/Auth` (OIDC, DEV token, session cache, roles), `Services/Live` (hub client, dedupe/ordering guard, backoff), `State` (UI preferences, refresh), `Components` (layout, shared, pages), `Configuration`.
* Per-circuit services: token holder, API client, hub connection, UI state. One hub connection per browser tab.

## 8. Phased plan and status

| Phase | Content | Status |
|---|---|---|
| 1 | Assessment, matrix | Done (this document) |
| 2 | Scaffold, layout, theme, auth, API client, hub client, error handling | Done, build + unit/component tests |
| 3 | Fleet overview | Done; trends are "Not available" (G-01, G-02) |
| 4 | Fleet grid, ATM detail, devices | Done |
| 5 | Alerts, events | Done within API limits (G-04 to G-06) |
| 6 | Cash | Done; CIM shows "Not available" until agents publish |
| 7 | Analytics, reports | Done within API limits (G-07) |
| 8 | Administration and RBAC | Read-only view of identity, roles, config (G-10) |
| 9 | Performance, security, integration testing | Security review and functional tests done; **load tests not run** (see test report) |
| 10 | DEV package | Package built; **Windows install not executed** |
