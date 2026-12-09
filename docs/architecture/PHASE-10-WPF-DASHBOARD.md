# ATM360 – Phase 10: WPF Dashboard

| | |
|---|---|
| **Phase** | 10 of 15 – WPF dashboard |
| **Builds on** | Phases 1 to 9 (approved and merged) |
| **Deliverables** | This document; [`src/Dashboard/ATM.Dashboard.Core`](../../src/Dashboard/ATM.Dashboard.Core/) (API client, live client, sign-in abstraction, view models, no WPF dependency); [`src/Dashboard/ATM360.Dashboard`](../../src/Dashboard/ATM360.Dashboard/) (WPF application: views, shell, MSAL sign-in); [`src/Server/ATM.Api.Contracts`](../../src/Server/ATM.Api.Contracts/) (the DTOs, now shared by the server and the client); 38 tests |
| **Target** | .NET 10, WPF (`net10.0-windows`), CommunityToolkit.Mvvm, SignalR client, MSAL |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK, real SQL Server) | **Not** verified here |
|---|---|
| Everything compiles with zero warnings, including the WPF project and its XAML (the Linux SDK can compile for Windows). | **The WPF application has never been started.** There is no Windows machine and no display. No window has been rendered, so layout, spacing, DPI behaviour, colours and the look of every view are unseen. |
| 29 view-model tests with fakes: paging, filters, command availability by state and role, optimistic-concurrency handling, live updates, ordering, duplicate suppression, stale-response protection, connection-state text, navigation and live-group join and leave. | **XAML bindings are checked by the compiler for syntax only.** A misspelt property in a binding fails silently at run time in WPF (it shows nothing). The bindings were written against the view-model and DTO property names; they were not checked mechanically or by running. This is the largest remaining risk in this phase. |
| 9 tests run the real client, the real view models and the real SignalR client against the real API and database: reads, error mapping, alert commands with ETags, two operators racing on one alert, live delivery to a scoped user, the fleet feed for an unrestricted user. | **Sign-in.** `MsalTokenProvider` compiles but has never run against AD FS or Entra ID. The redirect URI, scopes and system-browser flow need a lab check. |
| The OpenAPI contract and all earlier suites still pass (the shared contracts project moved out of the API without a behaviour change). | **Accessibility with a screen reader, high-contrast themes, keyboard-only walk-through, 4K/150 % scaling.** Automation names and keyboard bindings are set in the XAML; none has been tried. |

## 1. Structure

```mermaid
flowchart LR
    subgraph WPF["ATM360.Dashboard (net10.0-windows)"]
        V["Views<br/>XAML only, no logic"]
        APP["App: composition root,<br/>settings, error log"]
        MSAL["MsalTokenProvider"]
    end
    subgraph CORE["ATM.Dashboard.Core (net10.0, no WPF)"]
        SH["ShellViewModel"]
        PG["Page view models<br/>Fleet, AtmList, AtmDetail,<br/>Alerts, Cash"]
        CL["DashboardApiClient"]
        LV["DashboardLiveClient"]
        UI["UserInfo (claims, display only)"]
    end
    CON["ATM.Api.Contracts<br/>DTOs and name maps"]
    subgraph SRV["ATM360.Api (Phase 9)"]
        REST["REST /api/v1"]
        HUB["DashboardHub"]
    end
    V --> SH --> PG
    PG --> CL --> REST
    SH --> LV --> HUB
    APP --> SH
    APP --> MSAL --> CL
    CL --> CON
    REST --> CON
    PG --> CON
```

**Why the split.** All behaviour lives in `ATM.Dashboard.Core`, which has no WPF reference and so runs and is tested on any machine, including the build server. The WPF project holds XAML and a few converters; it is deliberately thin because it is the part that cannot be tested here. **Why a shared contracts project.** The server and the client previously could drift: the server's DTOs now live in `ATM.Api.Contracts` and both sides compile against the same types, with the OpenAPI snapshot test guarding the wire format.

## 2. How the screen stays current

```mermaid
sequenceDiagram
    participant U as Operator
    participant S as ShellViewModel
    participant P as Page view model
    participant A as REST API
    participant H as Dashboard hub
    U->>S: opens dashboard
    S->>S: read user and roles from token (display only)
    S->>H: connect, try JoinFleet
    alt unrestricted scope
        H-->>S: joined (fleet feed)
    else region or vendor scope
        H-->>S: refused, client carries on without it
    end
    S->>A: load first page
    loop every RefreshSeconds (default 30)
        S->>P: reload current page
        P->>A: GET (only the newest response is applied)
    end
    H--)P: AlertChanged (update, insert or remove the row)
    U->>S: open an ATM
    S->>H: JoinAtm(terminal)
    H--)P: EventsAccepted (new events appear at the top)
    Note over S,H: connection drops: banner changes, polling continues<br/>connection returns: groups rejoined, current page reloaded
```

**Three layers of freshness, none of them trusted alone.** The REST call is the truth. The periodic refresh guarantees the screen is never more than 30 seconds stale even if the live feed is down. Live deltas make the common case immediate. After a reconnect the client rejoins its groups and reloads, because deltas sent while it was away are gone; the hub does not replay.

**Stale responses.** Each page numbers its loads. A slow response from an older request that arrives after a newer one is discarded (there is a test that holds the first response back and releases it late).

**Scoped users have no fleet feed.** The hub refuses `JoinFleet` unless the user's scope is unrestricted (Phase 9 design: a region group cannot filter per vendor). The client treats that as normal, shows "Live (ATM feeds only; lists refresh every 30 s)" and relies on the periodic refresh for lists. Opening an ATM still gives a live event feed for that ATM.

## 3. Screens

| Screen | What it shows | Notes |
|---|---|---|
| **Fleet** | Totals, open and critical alerts, ATMs in maintenance, counts by operational state, connectivity, health, region and vendor | One call, cached 5 s on the server per scope. An empty fleet shows a message that points at access rather than a blank page. |
| **ATMs** | Filterable, paged list: search (terminal, branch, city), state, connectivity, health, vendor. Double-click or Enter opens the detail. | Filters reset to page 1. A failed reload keeps the page already on screen and shows the error above it. |
| **ATM detail** | Summary, software versions, devices with status, cassettes with fill bars, newest-first event history with live additions, severity filter, "load older events" | Event list is capped at 500 rows in memory. Live events respect the severity filter and never duplicate a row already loaded. |
| **Alerts** | Live or filtered list ordered by severity then recency, selected alert with its history, Acknowledge, Resolve, Suppress, Unsuppress, Reopen | See section 4. |
| **Cash** | Cassettes that are low, empty, inoperative or flagged, worst first, with fill bar and data-quality flag | Reads the Phase 3 view through the API. |

Status is always shown as **text on a coloured chip**, never colour alone. Every input and grid has an `AutomationProperties.Name`; F5 refreshes; Enter in the search box applies filters.

## 4. Alert commands in the UI

* The buttons are enabled by **state and role together**: Acknowledge needs an Open alert and the Operator role; Resolve and Suppress need a typed reason; Suppress, Unsuppress and Reopen need Supervisor. The role comes from the token and only drives what is shown. The server decides, and a test confirms a Viewer who somehow calls Acknowledge gets "Your role does not allow this".
* Every command sends the ETag of the alert **as the operator last saw it**. If someone else changed it first, the server refuses (412). The dashboard reloads that alert, says "Someone else changed this alert first. It has been reloaded; check it and try again." and keeps that message visible even when the reload makes the alert leave the current filter (a defect found while writing the test: the message used to be erased by the reload).
* A real two-operator race is tested end to end: Ann acknowledges, Bob, working from the old view, tries to resolve and is refused, and the database still holds Acknowledged.
* A live change from another operator updates the row in place, removes it if it no longer matches the filter, and inserts new ones in severity order.

## 5. Sign-in and configuration

`appsettings.json` ships unconfigured on purpose. The application refuses to start and lists what is missing until `appsettings.Local.json` sets the server address and the identity provider details.

| Setting | Meaning |
|---|---|
| `Dashboard:ApiBaseUrl` | Address of the user-facing site. A placeholder host is rejected. |
| `Dashboard:RefreshSeconds` (default 30, minimum 5), `PageSize` (10 to 200) | Polling interval and list size |
| `Dashboard:RequestTimeoutSeconds` | HTTP timeout; a timeout is reported as "server cannot be reached" |
| `Auth:Mode` | `Msal` (interactive sign-in in the system browser; tokens cached and refreshed by MSAL) or `Token` (token from the `ATM360_TOKEN` environment variable, for labs) |
| `Auth:Authority`, `ClientId`, `Scopes`, `RedirectUri` | Identity provider registration |

The dashboard never stores or sees a password. Unhandled errors in a page are written to `%LOCALAPPDATA%\ATM360\dashboard-errors.log` and a message is shown instead of closing the console.

## 6. Risks and mitigations

| Risk | Mitigation |
|---|---|
| A binding typo shows an empty cell and nobody notices. | All logic is in tested view models; views only bind. First action when a Windows machine is available: run the application against the seeded database and walk every screen. A UI automation or snapshot test project is a candidate for Phase 15. |
| The window cannot be tested for layout here. | Plain `DockPanel`, `Grid` and `DataGrid`, no custom controls, no fixed pixel layouts except the detail panel (420) and the command panel (360). |
| An operator keeps a console open for a week and the token expires. | The shell re-reads the token each refresh, shows "Token expired. Sign in again." and MSAL renews silently when it can. |
| Large fleets make the ATM list heavy. | Server-side paging and filtering only; the client never loads the whole fleet. |
| A flood of live events freezes the UI. | Events are applied on the UI thread in batches as the hub delivers them, capped at 500 rows. Not load-tested. |
| Arabic users. | **Not handled.** Right-to-left layout and Arabic strings are not implemented; all text is English. Raise it now if it is a requirement. |

## 7. Not in this phase

Health score trend charts (the data is loaded into the detail view model but no chart is drawn), a map, dark theme and per-user layout, maintenance-window and configuration screens (Phase 13), alert creation (Phase 11), localisation and right-to-left layout, an installer (Phase 15), and a UI automation test project.

## 8. Tests

* `tests/ATM.Dashboard.Tests` – 29 tests with fakes, no network, no database.
* `tests/ATM.Api.Tests/DashboardClientTests` – 9 tests; 7 need the database (set `ATM360_TEST_SQL`).
