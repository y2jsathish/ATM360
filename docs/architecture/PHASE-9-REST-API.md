# ATM360 – Phase 9: REST API

| | |
|---|---|
| **Phase** | 9 of 15 – REST API |
| **Builds on** | Phases 1 to 8 (approved and merged) |
| **Deliverables** | This document; data layer [`src/Server/ATM.Server.Data`](../../src/Server/ATM.Server.Data/) (EF Core over the Phase 3 schema); API host [`src/Server/ATM360.Api`](../../src/Server/ATM360.Api/); 110 tests in [`tests/ATM.Api.Tests`](../../tests/ATM.Api.Tests/); committed OpenAPI contract [`docs/api/openapi.v1.json`](../api/openapi.v1.json) |
| **Target** | .NET 10, ASP.NET Core minimal APIs, EF Core 10, SQL Server, warnings-as-errors, nullable enabled |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK, real SQL Server 2022 with the Phase 3 scripts deployed) | **Not** verified here |
|---|---|
| Zero build warnings. 110 API tests pass: 42 of them run against the real database and the other 68 are unit and contract tests (the database tests exercise the EF model, the views, the computed column, the check constraints, the unique index, the audit chain procedure and the partitioned event table, all exercised and not mocked). The other five projects still pass: 574 tests in the solution. | **Real identity provider.** Tokens in the tests are signed with a development key. Validation against AD FS or Entra ID (metadata discovery, key rollover, claim names your IdP actually emits) is configured but not exercised. |
| Contract names (vendor, state, severity and the other twelve lookups) are compared with the `ref.*` tables in the deployed database, so the API cannot drift from the schema without a failing test. | **Real client certificates over TLS.** Tests present self-signed certificates through the test server. Kestrel/IIS client-certificate negotiation, chain trust and revocation (online CRL/OCSP) are not exercised; see section 6. |
| Least-privilege database access: the API test run was repeated connecting as a login in `atm360_api` only (28 tests pass) and the ingest tests as a login in `atm360_ingest` only (10 tests pass). | **Load.** Nothing here measured throughput. The ingest path is designed for hundreds of events per second per node; that is a design target, not a measurement. |
| Scope isolation, roles, optimistic concurrency, audit-chain integrity after commands, idempotent ingest, quarantine by hash only, SignalR group authorisation and delivery (real long-polling connections against the test server). | **IIS hosting** (ANCM, two sites, certificates, application pool identity), **WebSockets** transport and **multi-node** SignalR (no backplane; section 12). |
| The OpenAPI document is generated and compared with the committed snapshot on every test run. | **Browser/WPF clients.** None exist yet (Phase 10). |

Four defects were found by running against the real database rather than mocks. They are listed in section 11 because each would have shipped under a mocked test suite.

## 1. What was built

```mermaid
flowchart LR
    subgraph Clients
        WPF["WPF dashboard<br/>(Phase 10)"]
        AG["ATM agent<br/>(transport client: not yet built)"]
        OPS["Ops tools / scripts"]
    end
    subgraph SiteUser["IIS site: users (Features.Api, Features.DashboardHub)"]
        AUTHU["JWT bearer<br/>roles + scope claims"]
        EP["Read and alert endpoints<br/>/api/v1/*"]
        HUB["DashboardHub<br/>/hubs/dashboard"]
        AS["AlertService<br/>transitions + audit"]
    end
    subgraph SiteAgent["IIS site: agents (Features.Ingest)"]
        AUTHA["Client certificate<br/>CN = terminal id"]
        IN["Ingest endpoints<br/>/api/v1/ingest/*"]
        EV["EventValidator +<br/>EventIngestService"]
    end
    DATA["ATM.Server.Data<br/>EF Core, no migrations"]
    DB[("SQL Server<br/>Phase 3 schema")]
    WPF --> AUTHU --> EP --> DATA
    WPF -. "WebSocket / long polling" .-> HUB
    OPS --> AUTHU
    AUTHU --> AS --> DATA
    AG --> AUTHA --> IN --> EV --> DB
    DATA --> DB
    AS -. "AlertChanged" .-> HUB
    EV -. "EventsAccepted" .-> HUB
```

One binary, two roles. The same executable serves both IIS sites, and `Api:Features` switches which surface a site exposes. The agent-facing site never has user authentication on its endpoints and the user-facing site never maps the ingest routes. This keeps the Phase 1 decision (agents and people reach the platform through different sites, with different certificates, firewall rules and database logins) without two code bases.

## 2. Decisions and why

| Decision | Why | Alternative rejected |
|---|---|---|
| **EF Core maps the existing schema and never migrates it.** The scripts in `db/` stay the only way the schema changes. | The Phase 3 schema has partitioning, a hash-chained audit log, filtered unique indexes, temporal tables and role grants that EF migrations cannot express. A second source of truth would drift. | Code-first migrations. |
| **Minimal APIs, one `/api/v1` prefix, ProblemDetails for every error.** | Small surface, explicit routes, the OpenAPI document is generated from the same definitions. A version in the path is visible in logs, firewalls and API gateways. | MVC controllers; header versioning. |
| **Authorisation has two independent layers.** A role policy decides *what* a caller may do; a scope (region and vendor claims) decides *which ATMs* they may do it to. Scope is deny-by-default: no scope claim means no ATMs. | A bank dashboard user usually works one region. "Forgot to assign a scope" must fail closed. | Role only; scope stored in the database. |
| **Out-of-scope is reported as 404, never 403.** | A 403 confirms that the terminal exists. The hub gives the same answer for "unknown ATM" and "not yours", and a test compares the two messages. | 403. |
| **Alert commands are one transaction: alert row, history row, audit row.** If the audit append fails, the command fails. | An unaudited acknowledge, suppress or resolve is the thing an auditor asks about. Atomicity is cheaper than reconciling later. | Audit written after commit, best effort. |
| **Optimistic concurrency with the row version as ETag and `If-Match`.** | Two operators opening the same alert is routine in a NOC. A stale decision must not silently overwrite a newer one. `If-Match` is optional so scripts keep working; the UI should always send it. | Last write wins. |
| **Ingest is idempotent by the table's own key** `(OccurredUtc, AtmId, AgentSequence)`. Redelivery is absorbed as a duplicate; it is not an error. | Phase 7's journal replays after a crash or a network outage. The agent must be able to resend without asking what arrived. | A separate "seen" table; client-side acknowledgements only. |
| **Rejected events are quarantined as a SHA-256 and metadata, never the content.** | An event that carried a card number attribute must not be copied into another table in order to reject it. | Store the payload for diagnosis. |
| **Agent identity comes from the TLS client certificate subject (`CN=<terminal id>`) and an agent may only write for that terminal.** | A stolen token reaches every ATM; a certificate reaches one. | Shared API key. |

## 3. Authentication, roles and scope

```mermaid
flowchart TD
    R["Request"] --> A{"Path"}
    A -->|"/health/*, /openapi"| ANON["Anonymous"]
    A -->|"/api/v1/ingest/*"| CERT["Certificate scheme<br/>chain + revocation<br/>CN regex gives terminal id"]
    A -->|"/api/v1/*, /hubs/*"| JWT["JWT bearer scheme<br/>(hub: token in query string)"]
    CERT --> TC{"terminal in body<br/>equals certificate CN?"}
    TC -->|no| F403["403"]
    TC -->|yes| ING["Ingest"]
    JWT --> RP{"role rank >=<br/>endpoint minimum?"}
    RP -->|no| F403
    RP -->|yes| SC["Scope from claims:<br/>all, region, vendor"]
    SC --> Q["Every query filtered by<br/>VisibleAtmIds"]
    Q -->|"not visible"| N404["404"]
    Q -->|visible| OK["200"]
```

**Roles** form a hierarchy: Administrator contains Supervisor contains Operator contains Viewer. Auditor ranks with Viewer for this API (it reads the audit log through the database role, not through REST). An unknown role has rank 0, so a token with a role this API does not know gets 403 everywhere.

| Endpoint family | Minimum role |
|---|---|
| All reads (fleet, ATMs, events, history, alerts, reference) | Viewer |
| Acknowledge, resolve | Operator |
| Suppress, unsuppress, reopen | Supervisor |
| Ingest | Agent certificate (no user role) |

**Scope claims** (names configurable under `Api:Auth`): `atm360_scope_all = true` lifts the restriction. Otherwise `atm360_region` and `atm360_vendor` narrow the visible ATMs; when both are present both must match. No claim at all means nothing is visible. All queries go through one method, `ScopeContext.VisibleAtmIds`, so the rule lives in one place. The vendor claim accepts `DN`, `DieboldNixdorf`, `NCR`, `Hyosung`, `GRG`, `OKI`, `GenericXfs` or the number.

**Startup guards.** The development signing key is refused outside the Development environment (a test starts the host as Production and expects the failure). Outside development an authority and audience are required. Paging and batch limits are validated before the host starts.

## 4. Endpoints

All paths are under `/api/v1`. Errors are RFC 9457 ProblemDetails. The committed contract is [`docs/api/openapi.v1.json`](../api/openapi.v1.json); a test fails if the running API differs from it.

| Method and path | Purpose | Role |
|---|---|---|
| `GET /reference` | Every lookup table (names and numbers), so clients do not hard-code them | Viewer |
| `GET /fleet/summary` | Counts by operational state, connectivity, health, region, vendor; live and critical alerts; ATMs in maintenance. Cached 5 s per scope. | Viewer |
| `GET /fleet/cash-attention` | Cassettes that are low, empty, inoperative or flagged, worst first (500 max) | Viewer |
| `GET /atms` | Paged list. Filters: `region`, `vendor`, `operational`, `connectivity`, `health`, `search` (terminal, branch or city). Ordered by terminal id. | Viewer |
| `GET /atms/{terminalId}` | Detail with devices, current device status, cassettes (with percent full), health sub-scores | Viewer |
| `GET /atms/{terminalId}/events` | Event history, newest first, **cursor** paging. `from`/`to` (default last 24 h, at most 31 days), `minSeverity`, `type`, `limit`, `cursor` | Viewer |
| `GET /atms/{terminalId}/health-history` | Health score points over a window (default 7 days) | Viewer |
| `GET /atms/{terminalId}/cash-history` | Cassette level points over a window | Viewer |
| `GET /alerts` | Paged. Default is live alerts. `state` (`Live`, `All` or a state name), `minSeverity`, `terminalId`, `region`. Most severe first. | Viewer |
| `GET /alerts/{alertId}` | Alert with its full history; `ETag` header | Viewer |
| `POST /alerts/{alertId}/acknowledge` | Open to Acknowledged | Operator |
| `POST /alerts/{alertId}/resolve` | Live to Resolved; reason required | Operator |
| `POST /alerts/{alertId}/suppress` | To Suppressed until a time (at most 168 h); reason required | Supervisor |
| `POST /alerts/{alertId}/unsuppress` | Suppressed to Open | Supervisor |
| `POST /alerts/{alertId}/reopen` | Resolved to Open | Supervisor |
| `POST /ingest/events` | Agent batch (1 to 1000) | Agent certificate |
| `POST /ingest/heartbeat` | Agent liveness | Agent certificate |
| `GET /health/live`, `/health/ready` | Process alive; database reachable (3 s limit) | Anonymous |
| `/hubs/dashboard` | SignalR hub (section 8) | Viewer |

**Why events use a cursor, not page numbers.** `evt.HardwareEvents` is partitioned by month and grows continuously. `OFFSET` over it gets slower with every page, and new events shift page boundaries so a reader sees repeats or gaps. The cursor is `(OccurredUtc, AgentSequence)` of the last row and the query is a seek on the clustered key. A test pages 25 events in three requests and checks every one is seen exactly once, newest first. ATM and alert lists are small and bounded, so they use page numbers with a total.

**Time.** Every timestamp leaves the API as UTC with an explicit offset. The EF model reads `datetime2` as UTC (a conversion is applied to every date property) and a test checks the offset is zero.

## 5. Alert commands

```mermaid
stateDiagram-v2
    [*] --> Open
    Open --> Acknowledged: acknowledge
    Open --> Suppressed: suppress
    Open --> Resolved: resolve
    Acknowledged --> Suppressed: suppress
    Acknowledged --> Resolved: resolve
    Suppressed --> Suppressed: suppress (extends)
    Suppressed --> Open: unsuppress
    Suppressed --> Resolved: resolve
    Resolved --> Open: reopen
    Resolved --> Closed: archive job
    Closed --> [*]
```

Repeating a command that already holds (acknowledge an acknowledged alert, resolve a resolved one) is a successful no-op with no second history or audit row. An illegal move (acknowledge a suppressed alert, reopen an open one) is 409 with the reason. `Closed` is terminal for every command; this is tested as a rule, not just as examples.

```mermaid
sequenceDiagram
    participant C as Client
    participant A as API
    participant D as SQL Server
    participant H as Dashboard hub
    C->>A: POST /alerts/{id}/acknowledge, If-Match
    A->>D: read alert + ATM + vendor
    alt not in caller scope
        A-->>C: 404
    else If-Match does not match
        A-->>C: 412 with current ETag
    else illegal from this state
        A-->>C: 409 with reason
    else allowed
        A->>D: BEGIN TRAN
        A->>D: UPDATE alert (row version checked)
        A->>D: INSERT alert history
        A->>D: EXEC aud.usp_AppendAuditLog
        A->>D: COMMIT
        A-->>C: 200 alert + new ETag + X-Correlation-Id
        A--)H: AlertChanged (fire and forget)
    end
```

Two further protections are tested against the real database. A change that lands between the read and the save raises a concurrency error instead of overwriting. And reopening an alert when a newer live alert of the same kind exists for that device hits the unique index (`UQ_Alerts_OpenDedupe`) and is reported as 409, with nothing written, including no audit row.

## 6. Agent ingestion

```mermaid
flowchart TD
    B["POST /ingest/events<br/>batch of 1 to 1000"] --> C{"certificate CN =<br/>TerminalId?"}
    C -->|no| X403["403"]
    C -->|yes| L["Load ATM, vendor, devices"]
    L -->|"unknown or inactive"| X404["404"]
    L --> V["Validate each event"]
    V -->|"schema, window,<br/>forbidden attribute,<br/>unknown device"| Q["Quarantine:<br/>reason + SHA-256 + length"]
    V -->|ok| T["Truncate times to ms<br/>drop duplicates inside batch"]
    T --> F["One transaction of<br/>multi-row INSERTs (100 rows each)"]
    F -->|"commit"| OK["accepted = n"]
    F -->|"2627 / 2601"| R["Roll back, insert row by row,<br/>count collisions as duplicates"]
    R --> OK2["accepted + duplicates"]
    OK --> N["Notify hub"]
    OK2 --> N
    N --> RES["200 { accepted, duplicates,<br/>quarantined, lastAcceptedSequence }"]
```

**Validation rules.** Event id present; sequence positive; `EventType` 1 to 64 characters from `A-Z a-z 0-9 _ . -`; severity 1 to 5; class 0 to 5; device state 0 to 9; correlation key at most 64; `OccurredUtc` no older than 30 days and no more than 5 minutes in the future (configurable); attributes at most 2000 characters; the device, if named, must be registered for that terminal.

**Forbidden attributes.** An attribute whose name contains the word `pan`, `pin`, `pinblock`, `track`, `track1-3`, `cvv`, `cvv2`, `cvc`, `secret`, `password`, `key`, `keyblock` or `cardnumber` is quarantined. Names are split into words first (on punctuation and camel-case), so `tracking`, `company`, `keyboard`, `monkey` and `spinner` are accepted. This is a safety net: the agent (Phase 4) never reads card or PIN data, so an event that carries such a name is a defect or an attack and must not be stored.

**Why a quarantine row has no content.** It stores the reason, the event id, a SHA-256 of the payload and its length. A test sends an event whose attribute contains a card-number-shaped value and asserts the value appears nowhere in the quarantine table.

**Why not `SqlBulkCopy`.** The first version used it. Under the least-privilege `atm360_ingest` login it failed: bulk copy reads the table's metadata with a `SELECT`, which the Phase 3 role deliberately does not grant on `evt.HardwareEvents`. Rather than widen the role, ingestion uses multi-row `INSERT` statements (15 parameters per row, 100 rows per statement, well under the 2100-parameter limit) inside one transaction. That needs only `INSERT`.

**Heartbeat** calls the Phase 3 procedure `core.usp_UpsertHeartbeat`, which also writes the sampled history used for connectivity trends.

**What ingestion does not do yet.** It stores events and heartbeats. It does not update `core.DeviceStatus`, `core.CashCassette`, `core.ATM` state or `core.ATMHealth` from those events. Deriving current state from the event stream is the server-side worker (section 13). Until it exists the detail and fleet endpoints show whatever state the database holds.

## 7. Audit

Every alert command writes one row through `aud.usp_AppendAuditLog` in the same transaction: actor type `User`, the actor name from the token, an action such as `AlertAcknowledged`, the alert id, the caller's IP address, a correlation id (taken from `X-Correlation-Id` or generated, and returned in the response) and a small JSON detail with the old and new state, the terminal id and the note. The procedure serialises writers on one row and chains each record to the previous one by hash. A test runs `aud.usp_VerifyAuditChain` after several commands and asserts it reports nothing broken. Read endpoints are not audited: they are high volume and the data is already scoped. If the bank requires read auditing for specific records (for example the audit log itself) that is a policy decision for Phase 13.

## 8. Dashboard hub

Clients load a snapshot over REST, then join groups and receive deltas. Joining is authorised against the caller's scope on every call:

| Method | Who may call it |
|---|---|
| `JoinFleet` | Callers with the "all" scope only |
| `JoinRegion(region)` | Callers whose region claims include it **and who have no vendor restriction** |
| `JoinAtm(terminalId)` | Callers who can see that ATM. Unknown and not-yours give the same error text. |
| `Leave(group)` | Anyone |

Why vendor-restricted users cannot join regions: a region group carries every vendor's ATMs and the hub cannot filter per recipient. Rather than leak, those users join ATMs one by one. Events pushed: `AlertChanged` (the alert as returned by the API) and `EventsAccepted` (the accepted events of one ingest batch). A failed push is logged and never affects the commit that caused it. The token travels in the query string only for `/hubs/*` because browsers cannot set headers on a WebSocket.

## 9. Database access and role mapping (verified)

| Site | Database role | Used for | Verified |
|---|---|---|---|
| User site | `atm360_api` | `SELECT` on core, alr, cfg, events; `UPDATE alr.Alerts`; `INSERT alr.AlertHistory`; `EXECUTE aud.usp_AppendAuditLog` | 28 tests ran as a login in this role only, all pass |
| Agent site | `atm360_ingest` | `SELECT` on ATM, device and vendor; `INSERT evt.HardwareEvents`, `evt.QuarantinedEvents`; `EXECUTE core.usp_UpsertHeartbeat`, `aud.usp_AppendAuditLog` | 10 tests ran as a login in this role only, all pass |

The two sites must use different logins. The user site cannot insert events and the agent site cannot read them or touch alerts, so a compromise of the internet-facing agent site cannot rewrite alert history.

## 10. Vendor differences

The REST API is vendor-neutral by construction: Phases 5 and 6 normalise device classes, states and event types, and Phase 7 stamps the vendor on each event. What differs is limited to what the API exposes and filters on.

| | Diebold Nixdorf | NCR | Hyosung | GRG | OKI |
|---|---|---|---|---|---|
| In the API | `vendor=DieboldNixdorf` (alias `DN`); the `Vendor` field on ATMs and events | `NCR` | `Hyosung` | `GRG` | `OKI` |
| Scope claim value | `DN`, `DieboldNixdorf`, `1` | `NCR`, `2` | `Hyosung`, `3` | `GRG`, `4` | `OKI`, `5` |
| Cassette types | Same normalised list for every vendor (Dispense, Recycle, Deposit, Reject, Retract, Coin). Vendors that report recycling units as deposit plus dispense are normalised by the Phase 5 profile, not by the API. | | | | |
| Raw status codes | `rawXfsStatusCode` and `vendorDetail` pass through unchanged so support staff can compare with the vendor's own documentation. | | | | |

The vendor claim exists because several banks outsource per-vendor maintenance; a service company sees only its own fleet.

## 11. Problems found by testing against the real database

| Problem | Effect if shipped | Fix |
|---|---|---|
| **Invariant globalization is on for the whole repository** (`Directory.Build.props`, right for the agent). `Microsoft.Data.SqlClient` refuses to open a connection in that mode. | The API would have failed on every database call. | The server projects and their tests turn it off in their own project files, with a comment. |
| **The two ways of writing `datetime2(3)` disagree.** Bulk copy truncated sub-millisecond ticks; a parameterised insert rounds. The same event got two different keys on two deliveries. | The idempotency key would not hold: redelivered events would be stored twice, silently, in a table whose purpose is to reject exactly that. | Timestamps are truncated to the millisecond in application code before any path writes them. A unit test pins the rule. |
| **`SqlBulkCopy` needs `SELECT`** on the target table. | Worked as `sa`, failed under the real ingest role. | Replaced by multi-row inserts (section 6). The role grants were not widened. |
| **Dependency advisories.** `System.Security.Cryptography.Pkcs` 9.0.4 (through SqlClient), `Microsoft.OpenApi` 2.0.0 and the ASP.NET Core 10.0.0 SignalR packages carry known high-severity advisories, and the build treats those as errors. | Build failure, or a vulnerable dependency if the check had been turned off. | Central package management now pins the transitive versions (`Pkcs` 10.0.16, `Microsoft.OpenApi` 2.13.1) and moves ASP.NET Core and Extensions packages to 10.0.16. |

One behaviour worth knowing: a request with **no** client certificate to an ingest endpoint gets 403, not 401. That is how the ASP.NET Core certificate handler challenges. Clients should treat both as "not authenticated".

## 12. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Identity provider claims differ from the assumed names. | All claim names are configuration (`Api:Auth`). Decide the mapping with the bank's IAM team before Phase 10. |
| A user is given a role but no scope claim and sees an empty dashboard. | By design it fails closed. The reference endpoint and a clear empty state in the UI (Phase 10) should explain it. |
| Ingest endpoint flooded by a compromised terminal. | Rate limit per certificate thumbprint (600 requests/minute default), batch cap, 30-day window, certificate revocation. |
| Event tables grow without bound. | Partitioning and retention are Phase 3's; the API always queries a bounded window (31 days maximum). |
| The hub is single node. Events accepted on the agent site never reach hub clients connected to the user site, and two user-site nodes do not share groups. | Not solved in this phase. Section 13 proposes a backplane or a poll-based delta feed. Dashboards still work without live pushes by refreshing from REST. |
| Fleet summary and cash-attention scans at 50 000 ATMs. | Fleet summary is cached 5 s per scope. Cash attention is limited to 500 rows. Both read views over indexed tables. Not load-tested. |
| `If-Match` is optional, so a careless client can overwrite. | The WPF client (Phase 10) will always send it. Making it mandatory is a one-line change if you prefer. |
| Self-signed or unrevoked certificates accepted in production. | Production options keep chain validation and online revocation. Only the test host relaxes them, and it does so in test code. |

## 13. Not in this phase

1. **Agent transport.** The agent still has no network client, and there is no `AgentHub` or equivalent that the agent connects to. This phase delivers the server endpoints it will call; the agent-side sender (outbox from the Phase 7 journal, retry with backoff, certificate presentation, clock offset) is not in the 15-phase plan. See the decision at the end of this document.
2. **Server-side state derivation.** A worker that turns accepted events into `core.DeviceStatus`, `core.CashCassette`, `core.ATM` operational state and `core.ATMHealth`, and detects silent ATMs (`core.usp_GetSilentAtms` exists). Phases 11 and 12 consume it.
3. **Alert creation.** This API acknowledges, suppresses, resolves and reopens alerts. Raising and deduplicating them is the alerting platform (Phase 11).
4. **Hub backplane** (Redis or SQL) and multi-node SignalR.
5. **An audit-verification endpoint** and read-auditing (Phase 13).
6. **Maintenance windows, configuration and user administration endpoints** (Phase 13).

## 14. Configuration reference

`appsettings.json` ships safe defaults. A site sets `ConnectionStrings:Atm360` and the `Api` section.

| Key | Default | Meaning |
|---|---|---|
| `Api:Features:Api` / `Ingest` / `DashboardHub` / `OpenApi` | true / false / true / false | Which surface this site exposes. OpenAPI is also on in Development. |
| `Api:Auth:Authority`, `Audience` | none | Required outside Development. |
| `Api:Auth:RoleClaim`, `RegionClaim`, `VendorClaim`, `AllScopeClaim`, `UserNameClaim` | `roles`, `atm360_region`, `atm360_vendor`, `atm360_scope_all`, `preferred_username` | Claim names. |
| `Api:Auth:AgentSubjectPattern` | `CN=([^,]+)` | Group 1 of the certificate subject is the terminal id. |
| `Api:Ingest:MaxBatchSize`, `MaxEventAgeDays`, `MaxFutureMinutes`, `RequestsPerMinutePerTerminal` | 1000, 30, 5, 600 | Ingest limits. |
| `Api:Alerts:MaxSuppressionHours` | 168 | Longest suppression. |
| `Api:Paging:DefaultPageSize`, `MaxPageSize`, `MaxEventWindowDays`, `DefaultEventWindowHours` | 50, 200, 31, 24 | Query limits. |
| `Api:RequestsPerMinutePerUser` | 600 | Per user (or per address when anonymous). |
| `Api:FleetSummaryCacheSeconds` | 5 | 0 disables the cache. |
| `Api:LogDirectory` | empty | Adds a rolling Serilog file (30 days). |

Running the database tests: set `ATM360_TEST_SQL` to a connection string for a database deployed from `db/*.sql`; without it those tests are skipped and reported as skipped. `ATM360_TEST_APP_SQL` makes the app under test connect as a different (least-privilege) login. After an intended API change run the tests once with `ATM360_UPDATE_OPENAPI=1` to refresh the committed contract.

## 15. Decision for you

Phase 10 is the WPF dashboard, which consumes this API. Separately, the platform cannot receive data from a real ATM until the agent has a sender, and that work is not one of the 15 phases. I recommend adding it as a short phase (**9b: agent transport**) before the dashboard is validated end to end: an outbox that drains the Phase 7 journal to `/ingest/events` and `/ingest/heartbeat` with exponential backoff, client-certificate loading from the Windows store, clock-offset measurement, and health-check integration. The alternative is to defer it to Phase 15 (deployment), which means Phases 10 to 14 run on seeded data only.
