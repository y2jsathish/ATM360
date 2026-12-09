# ATM360 – Phase 1: Solution Architecture

| | |
|---|---|
| **Product** | ATM360 – Multi-Vendor ATM Hardware Monitoring Platform |
| **Vendors in scope** | Diebold Nixdorf (DN), NCR, Hyosung, GRG, OKI |
| **Phase** | 1 of 15 – Solution Architecture (no code) |
| **Status** | Draft for approval |
| **Repository state at start** | Empty (README only). Nothing to align with; this document establishes the baseline. |

> **How to read this.** Sections 1–10 map one-to-one to the ten required deliverables. Section 0 holds decisions that need your confirmation, because two of them (runtime version and OS baseline) change the plan. Statements about vendor-specific behaviour are marked **[verify]** where they must be confirmed against the vendor's SDK/XFS documentation in the Phase 5 spike. I have not assumed vendor internals that I cannot back.

---

## 0. Decisions needing your confirmation

| # | Topic | Finding | Recommendation |
|---|---|---|---|
| D1 | **.NET 8 lifecycle** | .NET 8 is an LTS release whose published end of support is **10 Nov 2026**, which has already passed as of today (Dec 2026). A banking platform should not start on an unsupported runtime. (Check the [.NET support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) to confirm.) | Keep the architecture runtime-neutral and **target .NET 10 LTS** (or .NET 8 only if a customer mandate or patch-extension agreement exists). Nothing in Phases 1–3 depends on this. Must be decided before Phase 4. |
| D2 | **ATM OS baseline** | Modern .NET runs only on Windows 10 1607+/Windows 11/Server 2012 R2+. ATM fleets frequently still contain Windows 7/8.1-era machines. | Assume **Windows 10 IoT Enterprise LTSC / Windows 11 IoT** on all ATMs. For older machines, a thin **.NET Framework 4.8 "legacy agent"** speaking the same wire contract (ADR-12). Please state your real OS mix. |
| D3 | **Agent bitness** | CEN/XFS Manager (`msxfs.dll`) and most vendor service providers are **32-bit**; a 64-bit process cannot load them. | Edge agent is published **win-x86**. Server components are x64. |
| D4 | **Redis-compatible store** | SignalR scale-out and the shared state cache need a backplane. SQL Server backplanes no longer exist in ASP.NET Core. | Add **Redis** (Linux VMs with Sentinel, or Memurai on Windows). This is the only non-Microsoft infrastructure component. |
| D5 | **Sizing assumption** | Fleet size not given. | Design baseline **10,000 ATMs**, with headroom to **50,000** without re-architecture. |
| D6 | **Identity provider** | Not given. | **Active Directory / AD FS or Entra ID via OIDC**; JWT issued by IdP, validated by the API. |
| D7 | **Monitoring is read-only** | Vendor ATM applications own the hardware. | ATM360 **never issues hardware-moving or card/PIN-touching commands** (see §10.4). Remote actions are out of scope for v1. |

If you reply "approve" I will proceed with the recommendations above.

---

## 1. High-Level Architecture

### 1.1 Architectural summary

ATM360 is a **two-tier, push-based** system:

* **Edge tier (on every ATM):** the *ATM360 Agent*, a Windows Service. It talks CEN/XFS locally through an abstraction layer and vendor adapters, normalizes everything into one canonical model, filters and de-duplicates, and buffers durably when offline.
* **Central tier (data center):** ingestion, event processing, alerting, persistence, REST API, SignalR hubs, and the WPF Operations Dashboard.

**Why push, outbound-only.** ATM networks are segregated and usually NATed or VPN-routed; inbound connections to ATMs are a security and operational non-starter. Agents dial out over mutually authenticated TLS. The central tier never needs a route to the ATM.

**Why edge intelligence.** Raw XFS is chatty (status events, retries). Normalizing at the edge keeps vendor knowledge in one place (the adapter), reduces WAN bandwidth, and lets the ATM keep monitoring and buffering during network outages.

```mermaid
flowchart LR
    subgraph ATMs["ATM Fleet - Edge Tier"]
        direction TB
        DN["DN ATM<br/>Agent + DN Adapter"]
        NCR["NCR ATM<br/>Agent + NCR Adapter"]
        HY["Hyosung ATM<br/>Agent + Hyosung Adapter"]
        GRG["GRG ATM<br/>Agent + GRG Adapter"]
        OKI["OKI ATM<br/>Agent + OKI Adapter"]
    end

    subgraph Central["Central Tier - Data Center"]
        direction TB
        GW["Ingestion Gateway<br/>ASP.NET Core + SignalR Agent Hub<br/>mTLS"]
        EP["Event Processor"]
        AE["Alert Engine"]
        MS["Monitoring Service<br/>Windows Service Worker<br/>fleet state, health, heartbeat watchdog"]
        DR["Data Repository<br/>EF Core / SQL Server"]
        API["API Layer<br/>REST + JWT"]
        SR["SignalR Layer<br/>Dashboard Hub"]
        CACHE[("Redis<br/>state cache + backplane")]
    end

    subgraph Consumers["Consumers"]
        DASH["Dashboard Layer<br/>WPF MVVM Operations Console"]
        NOTIF["Notification Channels<br/>Email / SMS / Teams / Webhook"]
        SIEM["SIEM / Windows Event Log"]
    end

    DN & NCR & HY & GRG & OKI -->|"outbound TLS 1.2+/mTLS<br/>canonical events + heartbeat"| GW
    GW --> EP
    EP --> DR
    EP --> CACHE
    EP --> AE
    MS --> DR
    MS --> CACHE
    MS --> AE
    AE --> NOTIF
    AE --> DR
    DR --> API
    CACHE --> API
    EP --> SR
    AE --> SR
    SR --> DASH
    API --> DASH
    API --> SIEM
```

### 1.2 Required building blocks and where they live

| Building block | Tier | Hosting | One-line responsibility |
|---|---|---|---|
| **XFS Abstraction Layer** | Edge | In-process library in the Agent | Safe, thread-correct access to CEN/XFS (P/Invoke, message pump, memory, error translation). Vendor-neutral. |
| **Vendor Adapter Layer** | Edge | In-process libraries, loaded by factory | Translates vendor XFS dialects/extensions into the canonical device model. |
| **Monitoring Service (edge half)** | Edge | Agent Windows Service | Polls/subscribes, computes device state, store-and-forward, heartbeat. |
| **Monitoring Service (central half)** | Central | Windows Service worker | Fleet state authority, silent-ATM detection, health scoring, scheduled jobs. |
| **Event Processor** | Central (and light version at edge) | Worker + ingestion pipeline | Validate, de-duplicate, correlate, persist, fan out. |
| **Alert Engine** | Central | Worker | Rules, severity matrix, suppression, escalation, notification. |
| **Data Repository** | Central | EF Core, SQL Server | Aggregates persisted via repositories and unit of work. |
| **API Layer** | Central | ASP.NET Core on IIS | Query/command surface, JWT/RBAC, audit. |
| **SignalR Layer** | Central | ASP.NET Core on IIS | Two hubs: Agent Hub (ingest) and Dashboard Hub (push to UI). |
| **Dashboard Layer** | NOC desktops | WPF + MVVM Toolkit | Operations console. |

---

## 2. Component Diagram

### 2.1 Logical components with Clean Architecture dependency rule

Dependencies point **inwards only**. Domain knows nothing about XFS, EF Core, SignalR or WPF.

```mermaid
flowchart TB
    subgraph Presentation["Presentation / Hosts"]
        AgentHost["ATM360.Agent<br/>Windows Service host - win-x86"]
        WorkerHost["ATM360.Server.Worker<br/>Windows Service host"]
        ApiHost["ATM360.Api<br/>ASP.NET Core + SignalR"]
        Wpf["ATM360.Dashboard<br/>WPF + MVVM Toolkit"]
    end

    subgraph Infrastructure["Infrastructure"]
        XfsCore["XFS.Core / XFS.Native / XFS.Events / XFS.Contracts<br/>XFS Abstraction Layer"]
        Adapters["Vendor Adapters<br/>DN / NCR / Hyosung / GRG / OKI / Generic-XFS"]
        Persistence["Persistence<br/>EF Core repositories, UnitOfWork"]
        Messaging["Transport<br/>SignalR client/server, outbox, store-and-forward"]
        Notify["Notification channels<br/>Email SMTP, SMS gateway, Teams, Webhook"]
        Obs["Observability<br/>Serilog, Windows Event Log"]
        Sec["Security services<br/>cert store, JWT validation, DPAPI"]
    end

    subgraph Application["Application"]
        UseCases["Use cases / handlers<br/>CQRS-lite commands and queries"]
        Monitor["Monitoring orchestration<br/>DeviceMonitor, HealthCalculator"]
        EventProc["Event pipeline<br/>filter, dedup, correlate, replay"]
        AlertEng["Alert engine<br/>rules, suppression, escalation"]
        Ports["Ports (interfaces)<br/>IATMDevice, IDeviceAdapterFactory,<br/>IRepository, INotificationChannel, IEventBus"]
    end

    subgraph Domain["Domain (pure .NET, no dependencies)"]
        Model["Aggregates and entities<br/>ATM, ATMDevice, CashCassette, Alert"]
        VO["Value objects<br/>CashLevel, HealthScore, AlertSeverity"]
        DomEvents["Domain events"]
    end

    AgentHost --> Monitor
    AgentHost --> Messaging
    AgentHost --> Adapters
    WorkerHost --> Monitor
    WorkerHost --> AlertEng
    ApiHost --> UseCases
    Wpf --> ApiHost

    Adapters --> XfsCore
    Adapters -. implements .-> Ports
    Persistence -. implements .-> Ports
    Messaging -. implements .-> Ports
    Notify -. implements .-> Ports

    Monitor --> Ports
    EventProc --> Ports
    AlertEng --> Ports
    UseCases --> Ports
    Monitor --> Model
    EventProc --> Model
    AlertEng --> Model
    UseCases --> Model
    Model --> VO
    Model --> DomEvents
```

### 2.2 Component responsibilities (the nine required definitions)

**1. Monitoring Service**
*Edge half (in the Agent):* enumerates configured XFS logical services, opens read-only sessions, registers for XFS events, performs periodic `WFSGetInfo` status/capability/cash-unit sweeps, runs the device state machine, computes local health, emits canonical events and heartbeats, and buffers durably when offline.
*Central half (Windows Service worker):* authoritative fleet state, **silent-ATM detection** (missed heartbeats beyond threshold → Offline, distinct from "device Offline"), health-score calculation, scheduled retention/rollup jobs. Uses a leader lease so only one instance runs singleton jobs.
*Patterns:* Observer (device/event subscriptions), State (device lifecycle), Template Method (poll cycle).

**2. XFS Abstraction Layer**
Vendor-neutral wrapper over `msxfs.dll`: `WFSStartUp/Open/Register/GetInfo/Execute/AsyncGetInfo/Close/Deregister/CleanUp`, structure marshalling, `WFSFreeResult` and `WFMAllocateBuffer/FreeBuffer` discipline, a dedicated **message-pump thread per process** hosting the hidden window that receives `WFS_*_EVENT` messages, error-code translation, and a thread-safety model (all XFS calls serialized per hService; events marshalled to a bounded queue). It exposes typed, class-level info (IDC, CDM, CIM, PTR, PIN, SIU, plus CAM/TTU where present) and **never** exposes raw pointers to callers. Detailed in §7.

**3. Vendor Adapter Layer**
One adapter per vendor implementing the same device interfaces (`ICardReader`, `ICashDispenser`, `ICashRecycler`, `IPrinter`, `IPINPad`, `ISIUDevice`). Adapters consume the XFS Abstraction Layer, apply a **vendor profile** (declarative quirk/extension mapping), and return canonical status objects. Created by `IDeviceAdapterFactory` (Factory) and selected by `IVendorDetector` (Strategy). A `GenericXfsAdapter` handles any XFS-compliant ATM with no vendor extensions, so an unknown or new vendor degrades gracefully rather than failing. Detailed in §6.

**4. Event Processor**
Pipeline: *validate → schema-version upgrade → idempotency check (EventId) → dedupe window → filter/severity classification → correlate → persist → publish*. Handles the four XFS event classes (System, Service, Execute, User) after the edge has mapped them to canonical event types. Supports **replay** from the persisted event store and from the edge outbox after reconnect. Observer pattern via `IEventBus`.

**5. Alert Engine**
Rule evaluation over canonical events and state transitions; severity matrix (event type × device class × vendor × site criticality); suppression (maintenance windows, flap damping, parent/child such as "network down" suppressing device alerts); correlation (group related faults into one incident); escalation timers; notification dispatch with retry and delivery audit. Detailed in Phase 11.

**6. Data Repository**
Repository + Unit of Work over EF Core/SQL Server. Aggregates: `Atm` (with `AtmDevice`, `CashCassette`), `Alert`, `EventLog`. High-volume append paths (events, heartbeats) use **bulk, set-based inserts** through a dedicated writer, not entity-by-entity tracking. Reads for dashboards go through **read models** (`AtmCurrentState`), not by replaying events.

**7. API Layer**
ASP.NET Core REST: versioned, paged, filterable, cached (short TTL), JWT bearer with role/claim authorization, audit-logged, Swagger/OpenAPI. Stateless; scale horizontally. Detailed in Phase 9.

**8. SignalR Layer**
Two hubs with different trust and traffic profiles:
* **AgentHub** – ATM → server. mTLS only. Methods: `RegisterAgent`, `PublishEvents(batch)`, `Heartbeat`, `ReportInventory`. Streaming upload for backlogs.
* **DashboardHub** – server → UI. JWT. Groups by `region`, `vendor`, `site`, `atm`, `alertCenter`. Server-side filtered; the client never receives the whole fleet's event stream.
Redis backplane for multi-node.

**9. Dashboard Layer**
WPF MVVM Toolkit console. Gets snapshots from the REST API, then live deltas from DashboardHub. Screens listed in Phase 10. Never talks to SQL Server directly.

### 2.3 Edge Agent internal structure

```mermaid
flowchart TB
    subgraph Agent["ATM360.Agent - Windows Service (x86)"]
        direction TB
        Sched["Poll scheduler and event subscriptions"]
        DM["Device Monitor per device<br/>state machine + health"]
        Fac["Adapter Factory + Vendor Detector"]
        subgraph Adp["Vendor Adapters"]
            A1["DN"]
            A2["NCR"]
            A3["Hyosung"]
            A4["GRG"]
            A5["OKI"]
            A6["Generic XFS"]
        end
        subgraph XAL["XFS Abstraction Layer"]
            Pump["Message pump thread"]
            Nat["P/Invoke + SafeHandles + memory mgmt"]
            Err["Error translation"]
        end
        EdgeEP["Edge Event Pipeline<br/>redact, filter, dedupe, sequence"]
        Outbox[("Durable outbox<br/>encrypted local store")]
        Tx["Transport client<br/>SignalR + REST replay<br/>failover endpoints"]
        Cfg["Config + enrollment + cert store"]
        Log["Serilog: file + Event Log"]
    end
    XFSMgr["CEN/XFS Manager msxfs.dll"]
    SP["Vendor XFS Service Providers"]
    HW[("ATM hardware")]

    Sched --> DM
    DM --> Fac
    Fac --> Adp
    Adp --> XAL
    XAL --> XFSMgr
    XFSMgr --> SP --> HW
    Pump -. XFS events .-> DM
    DM --> EdgeEP --> Outbox --> Tx
    Cfg --> Tx
    Cfg --> Fac
    Agent --> Log
```

---

## 3. Deployment Diagram

Two data centers (primary + DR). Active/active application tier in the primary; SQL Server Always On with synchronous replica in-DC and asynchronous replica in DR.

```mermaid
flowchart TB
    subgraph ATMNET["ATM Network zone (segregated)"]
        ATM1["ATM - Windows 10/11 IoT<br/>ATM360 Agent x86<br/>vendor XFS + vendor ATM app"]
        ATMn["... N ATMs"]
    end

    subgraph DMZ["DMZ"]
        FW1{{"Firewall / WAF"}}
        LB1["Load balancer<br/>TLS passthrough or mTLS terminate<br/>L7 health probes"]
    end

    subgraph DC1["Primary Data Center"]
        subgraph APP["Application tier - Windows Server 2022"]
            IIS1["IIS node A<br/>ATM360.Api + Hubs"]
            IIS2["IIS node B<br/>ATM360.Api + Hubs"]
            WRK1["Worker node A<br/>ATM360.Server.Worker<br/>Windows Service - leader"]
            WRK2["Worker node B<br/>ATM360.Server.Worker<br/>Windows Service - standby"]
        end
        subgraph CACHE["Cache tier"]
            R1[("Redis primary")]
            R2[("Redis replica + Sentinel")]
        end
        subgraph DATA["Data tier"]
            SQL1[("SQL Server 2022<br/>AG primary")]
            SQL2[("SQL Server 2022<br/>AG sync secondary")]
        end
        PKI["Internal PKI - AD CS"]
        SMTP["SMTP relay / SMS gateway / Teams webhook egress proxy"]
    end

    subgraph DC2["DR Data Center"]
        APPDR["App tier - warm standby<br/>IIS + Worker (stopped)"]
        SQL3[("SQL Server<br/>AG async secondary")]
        RDR[("Redis replica")]
    end

    subgraph NOC["NOC / Operations network"]
        W1["WPF Dashboard<br/>NOC workstation"]
        W2["WPF Dashboard<br/>supervisor"]
    end

    IDP["AD FS / Entra ID - OIDC"]
    SIEMX["SIEM"]

    ATM1 & ATMn -->|"443 outbound mTLS"| FW1 --> LB1
    LB1 --> IIS1 & IIS2
    IIS1 & IIS2 --> SQL1
    IIS1 & IIS2 --> R1
    WRK1 & WRK2 --> SQL1
    WRK1 & WRK2 --> R1
    SQL1 <-->|sync| SQL2
    SQL1 -.->|async| SQL3
    R1 --> R2
    R1 -.-> RDR
    WRK1 --> SMTP
    W1 & W2 -->|"HTTPS + WSS, JWT"| LB1
    W1 & W2 --> IDP
    IIS1 --> IDP
    ATM1 -. enrollment .-> PKI
    IIS1 & WRK1 -->|"Windows Event Log forwarding"| SIEMX
    DC1 -.->|"DNS failover / GSLB"| DC2
```

**Deployment notes**

* **IIS hosting:** ASP.NET Core Module in out-of-process or in-process mode (in-process recommended for throughput); WebSocket feature enabled; idle timeout disabled for hub app pool; `Always Running` start mode with application initialization so SignalR endpoints are warm after recycle.
* **TLS for mTLS:** Prefer terminating mTLS at IIS (client-certificate negotiation on the Agent Hub site only), so the application can read the client certificate identity. If the LB terminates, it must forward the validated cert thumbprint in a signed header, and IIS must trust only the LB.
* **Two IIS sites:** `agents.atm360.<domain>` (client cert required) and `api.atm360.<domain>` (JWT). Separate bindings, app pools, and firewall rules so a flaw in one surface does not expose the other.
* **Worker node:** Windows Service installed via `sc`/installer under a **gMSA**.
* **Agent deployment:** signed MSI (or vendor software-distribution tool such as the bank's ESD) delivering a Windows Service under a least-privilege virtual account, with Service Recovery set to restart on failure.

---

## 4. Communication Flow

### 4.1 Protocol matrix

| Path | Protocol | Auth | Direction | Notes |
|---|---|---|---|---|
| Agent → XFS | In-process P/Invoke to `msxfs.dll` | OS-local | n/a | Read-only usage |
| Agent → AgentHub | SignalR over WebSocket (long-poll fallback) | mTLS device cert | ATM → DC | Batched, sequenced, compressed |
| Agent → Ingestion REST | HTTPS | mTLS | ATM → DC | **Bulk replay** of backlog; idempotent by `EventId` |
| Dashboard → API | HTTPS REST | JWT bearer | NOC → DC | Snapshots, history, admin |
| Dashboard ← DashboardHub | SignalR WebSocket | JWT | DC → NOC | Live deltas only |
| Hub ↔ Hub nodes | Redis pub/sub backplane | Redis ACL + TLS | internal | |
| Server → SQL Server | TDS, TLS | gMSA / Windows auth | internal | |
| Alert → channels | SMTP/TLS, HTTPS (SMS, Teams, webhook) | per channel | DC → external | Through egress proxy |

**Why SignalR for ingest rather than gRPC or plain REST:** the brief mandates SignalR; it gives auto-reconnect semantics, a long-lived outbound channel (which also leaves the door open for future server→agent commands such as "send a diagnostics bundle"), and works through the proxies common in ATM networks. REST bulk replay is kept as a second path because large backlogs after multi-hour outages are better sent as idempotent bulk batches than through a single long-lived stream.

### 4.2 Agent enrollment and connection

```mermaid
sequenceDiagram
    autonumber
    participant Inst as Installer / ESD
    participant Ag as ATM360 Agent
    participant PKI as AD CS (enrollment endpoint)
    participant GW as AgentHub (IIS)
    participant DB as SQL Server

    Inst->>Ag: Install MSI with one-time enrollment token, ATM ID, endpoints
    Ag->>PKI: CSR (key generated locally, non-exportable) + token over TLS
    PKI-->>Ag: Device certificate (short-lived, auto-renew)
    Ag->>GW: Connect (mTLS)
    GW->>GW: Validate chain, revocation, map thumbprint to ATM ID
    GW->>DB: Upsert agent session, record agent version
    GW-->>Ag: Hello(serverTime, config version, ingest limits)
    Ag->>GW: ReportInventory(vendor, XFS version, devices, capabilities)
    GW->>DB: Upsert ATMDevice and capabilities
    GW-->>Ag: Ack (config delta if any)
    loop every N seconds (default 30)
        Ag->>GW: Heartbeat(seq, uptime, agent health, buffered count)
    end
```

### 4.3 Event flow (online)

```mermaid
sequenceDiagram
    autonumber
    participant HW as Hardware
    participant SP as Vendor XFS SP
    participant X as XFS Abstraction Layer
    participant AD as Vendor Adapter
    participant EE as Edge Pipeline
    participant OB as Outbox
    participant GW as AgentHub
    participant EP as Event Processor
    participant DB as SQL Server
    participant AE as Alert Engine
    participant DH as DashboardHub
    participant UI as WPF Dashboard

    HW->>SP: Hardware condition changes (e.g. cassette low)
    SP->>X: WFS_SERVICE_EVENT / WFS_USER_EVENT posted to pump window
    X->>AD: Typed event (WFSRESULT copied, freed)
    AD->>EE: CanonicalEvent(CashLow, CDM, unit 2, level 8%)
    EE->>EE: Redact, filter, dedupe, assign sequence
    EE->>OB: Persist (durable)
    OB->>GW: PublishEvents(batch)
    GW->>EP: Validate, idempotency check
    EP->>DB: Bulk insert HardwareEvents, upsert AtmCurrentState
    EP->>AE: Evaluate rules
    AE->>DB: Insert Alert (if rule fires)
    EP->>DH: Publish delta
    AE->>DH: Publish alert
    DH-->>UI: Push to subscribed groups
    GW-->>OB: Ack(seq) then outbox trims
```

### 4.4 Offline / store-and-forward

```mermaid
sequenceDiagram
    autonumber
    participant Ag as Agent
    participant OB as Outbox
    participant Net as Network
    participant GW as Ingestion

    Ag->>OB: Append events (seq 1001..1450)
    Ag-xNet: Connection lost
    Note over Ag,OB: Monitoring continues. Outbox bounded by size and age.<br/>Overflow policy: keep all Critical, coalesce Info, drop oldest Debug.
    Ag->>Ag: Reconnect with exponential backoff + jitter, try secondary endpoint
    Net-->>Ag: Connection restored
    Ag->>GW: Hello(lastAckedSeq=1000)
    GW-->>Ag: Resume from 1001
    Ag->>GW: Bulk replay in ordered chunks (REST), rate-limited
    GW-->>Ag: Ack(1450)
    Ag->>OB: Trim
    Note over GW: Late events keep original device timestamp.<br/>Alert Engine evaluates on event time and marks replayed=true,<br/>so stale faults do not page people.
```

### 4.5 Alert dispatch

```mermaid
sequenceDiagram
    autonumber
    participant EP as Event Processor
    participant AE as Alert Engine
    participant DB as SQL Server
    participant CH as Channel (Email/SMS/Teams/Webhook)
    participant DH as DashboardHub

    EP->>AE: StateChanged / EventAccepted
    AE->>AE: Match rules, check suppression, correlate to open incident
    alt New or escalated
        AE->>DB: Alert + AlertHistory (transactional outbox)
        AE->>DH: Alert pushed to Alert Center
        AE->>CH: Send (retry with backoff, circuit breaker)
        CH-->>AE: Delivered / failed
        AE->>DB: Delivery audit
        AE->>AE: Start escalation timer
    else Duplicate or suppressed
        AE->>DB: Increment occurrence count only
    end
    Note over AE: Auto-resolve when clearing event arrives for N seconds
```

### 4.6 Delivery semantics

* **At-least-once** from agent to server; **idempotent** processing via `EventId` (GUID generated at the edge) plus per-agent monotonic `Seq`. Net effect: effectively exactly-once persistence.
* **Ordering** guaranteed per ATM (by `Seq`), not globally.
* **Backpressure:** server returns ingest limits in `Hello`; the agent reduces batch rate on `429`/throttle messages.
* **Clock skew:** events carry device UTC time and agent-observed time; server stores both and the skew; the Agent syncs a time offset in `Hello`.

---

## 5. Technology Stack Justification

| Technology | Role | Why it fits this problem | Trade-off / mitigation |
|---|---|---|---|
| **.NET (see D1)** | All components | One language across edge, server and desktop; first-class P/Invoke for XFS; Windows Service hosting; long-term support when on an LTS release. | Runtime must be a supported LTS (D1). Trimmed/self-contained x86 agent publish keeps footprint small. |
| **ASP.NET Core** | API + hubs | High throughput, Kestrel/IIS hosting, built-in auth, health checks, versioning, OpenAPI. | Needs WebSocket enabled on IIS; tune app pool. |
| **SignalR** | Agent ingest + dashboard push | Persistent connection with reconnect, groups, streaming, fallback transports. | Needs backplane for scale-out (Redis, D4). Per-connection memory cost → shard hubs by role. |
| **EF Core** | Persistence | Productive mapping for aggregates, migrations, change tracking for the domain model. | Not suited to bulk event ingestion → use `SqlBulkCopy`/set-based writers for hot paths; EF for aggregates and queries. |
| **SQL Server** | System of record | Banking standard; TDE, Always On, partitioning, columnstore for history, mature DR. | Licence cost; partitioning and retention must be designed (Phase 3). |
| **Redis** (D4) | State cache + SignalR backplane | Sub-ms reads for fleet current state; pub/sub for hubs. | Extra component; failure degrades to SQL reads (cache is never the source of truth). |
| **WPF + MVVM Toolkit** | Operations console | Rich real-time, data-dense UI (heat maps, charts), mature on Windows NOC desktops; source-generated MVVM keeps ViewModels small and testable. | Windows-only; acceptable for NOC. API is UI-agnostic so a web UI can be added later. |
| **Windows Service (Worker Service template)** | Agent and central worker | Runs without logon, restart-on-failure, Event Log integration, gMSA support. | Must handle service lifecycle and graceful shutdown with XFS cleanup. |
| **Serilog** | Structured logging | Structured, enrichers (AtmId, Vendor), rolling files, Event Log sink, bounded on-ATM disk use. | Logging volume on ATM must be capped; PII/PAN redaction enrichers are mandatory. |
| **Windows Event Log** | Local operational events and SIEM hook | Banks already forward it to SIEM; no extra agent. | Only warning+ and lifecycle events go there; detailed logs stay in files. |
| **IIS / Windows Server** | Hosting | Matches the bank's operating model, patching, and audit tooling. | Document IIS hardening (Phase 15). |
| **Mermaid** | Diagrams | Diagrams live as text in the repo, reviewed in PRs. | |

**Patterns and where they are applied**

| Pattern | Application |
|---|---|
| Clean Architecture | Domain / Application / Infrastructure / Hosts, inward dependencies only |
| DDD | Aggregates `Atm`, `Alert`; value objects `CashLevel`, `HealthScore`, `AlertSeverity`; domain events |
| Repository + Unit of Work | Persistence ports in Application, EF Core implementations in Infrastructure |
| Dependency Injection | Microsoft.Extensions.DependencyInjection in every host; vendor adapters registered by module |
| Adapter | One per vendor over the common XFS layer, plus Anti-Corruption Layer semantics |
| Factory | `IDeviceAdapterFactory` builds adapter + devices from vendor + capabilities |
| Strategy | Vendor detection, health scoring per device class, alert-rule evaluators, overflow policies |
| Observer | XFS events → monitors → event bus → alert engine/SignalR |
| State | Device state machine (Online → Warning → Error → OutOfService …) |
| Outbox | Edge outbox and server transactional outbox for alerts |
| Circuit Breaker / Retry | Transport, notification channels (Polly) |

---

## 6. Multi-Vendor Strategy

### 6.1 Principle

> **CEN/XFS is the contract. Vendor adapters are the exception handlers.**
> Everything achievable with standard XFS goes through the common path. Vendor code exists only to (a) fill standard gaps, (b) decode vendor extensions, and (c) correct known deviations.

### 6.2 Three-layer vendor model

```mermaid
flowchart TB
    L1["Layer 1 - Standard XFS mapping<br/>common to all vendors<br/>WFS_INF_xxx_STATUS / CAPABILITIES / CASH_UNIT_INFO and events"]
    L2["Layer 2 - Vendor Profile (declarative JSON, versioned)<br/>extension keys in lpszExtra, status code remaps,<br/>sensor mapping, poll intervals, known-quirk flags"]
    L3["Layer 3 - Vendor Adapter code (only when L2 is insufficient)<br/>proprietary commands/structures, multi-step reads"]
    CM["Canonical Device Model<br/>CardReader, Dispenser, Recycler, Printer, PINPad, SIU, CashCassette"]

    L1 --> CM
    L2 --> L1
    L3 --> L2
```

Layer 2 as data means a vendor quirk discovered in the field can often be fixed by shipping a **profile update** through central configuration, without redeploying the agent binary. Profiles are signed.

### 6.3 How all five vendors connect through the common architecture

```mermaid
flowchart LR
    subgraph Vendors["ATM stacks (vendor-owned)"]
        direction TB
        V1["DN stack<br/>XFS SPs"]
        V2["NCR stack<br/>XFS SPs"]
        V3["Hyosung stack<br/>XFS SPs"]
        V4["GRG stack<br/>XFS SPs"]
        V5["OKI stack<br/>XFS SPs"]
    end
    MGR["CEN/XFS Manager<br/>msxfs.dll"]
    subgraph XAL["XFS Abstraction Layer (one implementation)"]
        XN["P/Invoke, pump, memory, errors"]
    end
    DET["IVendorDetector (Strategy)"]
    FAC["IDeviceAdapterFactory (Factory)"]
    subgraph ADP["Vendor Adapters (Adapter pattern)"]
        direction TB
        D1["DNAdapter + profile"]
        D2["NCRAdapter + profile"]
        D3["HyosungAdapter + profile"]
        D4["GRGAdapter + profile"]
        D5["OKIAdapter + profile"]
        D6["GenericXfsAdapter"]
    end
    IFACE["Common interfaces<br/>ICardReader, ICashDispenser, ICashRecycler,<br/>IPrinter, IPINPad, ISIUDevice"]
    CANON["Canonical models and events"]
    PIPE["Edge pipeline then Central tier<br/>(identical for all vendors)"]

    V1 & V2 & V3 & V4 & V5 --> MGR --> XN
    XN --> DET --> FAC --> ADP
    ADP --> IFACE --> CANON --> PIPE
```

Beyond the adapter, **nothing in the central tier knows a vendor exists** except as a `VendorType` attribute used for reporting, thresholds and profile selection. That is the success criterion for the abstraction.

### 6.4 Vendor detection (priority order)

1. **Explicit configuration** from enrollment (`Vendor`, `Model`), which is authoritative.
2. **XFS service-provider identification**: logical service names and the provider description returned in `WFSGetInfo` capability/identification data.
3. **Installed-software and registry fingerprint** (vendor ATM application, XFS registry hive layout) **[verify per vendor]**.
4. **Fallback:** `GenericXfsAdapter` and a "vendor unknown" flag raised to operations for classification.

Mismatches between configured and detected vendor raise an operational alert rather than silently choosing.

### 6.5 Vendor differences that the design must absorb

> These are architectural differences and typical integration risks, stated at a level I can defend generally. Exact extension keys, command codes and SP behaviour **must be confirmed from each vendor's SDK documentation and on real devices** (Phase 5 spike with a recorded-response conformance suite).

| Concern | DN | NCR | Hyosung | GRG | OKI |
|---|---|---|---|---|---|
| **Typical host stack** | Vendor ATM application suite on top of XFS (ProTopas/ProCash/Agilis family) | APTRA-based XFS stack | MoniPlus-family application on XFS | GRG-supplied XFS service providers and ATM application | OKI-supplied XFS service providers and application |
| **Standard XFS coverage** | High: IDC, CDM, CIM, PTR, PIN, SIU | High | High | High on core classes | High on core classes |
| **Cash recycling model** | Recycler may surface via CDM + CIM units or a combined model | Recyclers expose cash-in via CIM and dispense via CDM with shared units | Recycler units commonly modelled across CDM/CIM | Recycler (cash-in/out) modules across CDM/CIM | Recycler variants across CDM/CIM |
| **Vendor extensions** | Extra info via `lpszExtra` and vendor-specific info categories | Same mechanism, own keys | Same mechanism, own keys | Same mechanism, own keys | Same mechanism, own keys |
| **SIU sensor semantics** (door, safe, tamper, vibration) | Sensor indices and names vary; mapping required | Differs; mapping required | Differs; mapping required | Differs; mapping required | Differs; mapping required |
| **Status granularity** | Fine-grained device + "fraud/tamper"-style conditions via extras | Fine-grained, often rich cash unit status | Medium; some conditions only in vendor extras | Medium; documentation language/availability may vary | Medium |
| **XFS spec version negotiated** | Often 3.x; some older estates 2.0/3.0 | 3.x common; older estates exist | Mixed | Mixed | Mixed |
| **Event behaviour** | Standard four classes, vendor-specific codes | Same | Same | Same | Same |
| **Risk to watch** | Proprietary status only in extras | Multiple SP versions in one fleet | Sparse documentation for extras | Locale/doc quality; cash unit mapping | Smaller installed base → fewer reference traces |

The honest summary: **the five vendors differ much less in the XFS verbs than in (1) sensor/status mapping, (2) cash-unit models for recyclers, (3) extension keys, (4) XFS spec version per estate, and (5) how safely a second application can coexist with the vendor's ATM application.** The architecture isolates exactly those five variation points in adapters and profiles.

### 6.6 Vendor-neutral canonical capabilities

Each adapter publishes a **capability set** at inventory time (`CanReportCassetteLevels`, `HasTamperSensor`, `SupportsCashUnitEvents`, …). The central tier and dashboard render and score according to capabilities, so "feature unavailable on this vendor/model" is shown as **Not Supported** and excluded from health scoring, never as a false "Healthy".

### 6.7 Verification strategy for multi-vendor correctness

* **Contract tests:** one shared test suite every adapter must pass against the common interfaces.
* **Golden-trace tests:** recorded `WFSRESULT`-equivalent payloads per vendor/model as fixtures.
* **XFS simulator** for CI (scripted service provider), plus a **hardware lab matrix** before each release.
* **Canary rollout** per vendor model in production.

---

## 7. XFS Integration Strategy

### 7.1 Coexistence rule (most important ATM-specific constraint)

The vendor ATM application owns the devices and runs customer transactions. ATM360 is a **guest**. Therefore:

* ATM360 uses **only information queries and event registration**. It opens logical services with the XFS-defined shared-access behaviour and **does not call `WFSLock`** and **does not call hardware `Execute` commands** (§10.4 allow-list).
* Polling cadence is conservative and adaptive; polling is suspended or slowed during an active transaction if the adapter can detect it, to avoid interfering with SP timing.
* If a vendor stack does **not** tolerate a second client on a logical service **[verify]**, the adapter selects an alternative **safe path** (e.g. the vendor's monitoring API, status file, or SNMP/WMI source) behind the same interface. The abstraction is built for exactly this substitution.

### 7.2 XFS session lifecycle

```mermaid
sequenceDiagram
    autonumber
    participant M as Device Monitor
    participant X as XFS Abstraction Layer
    participant T as Pump thread (hidden window)
    participant XM as XFS Manager
    participant SP as Service Provider

    M->>X: StartSession()
    X->>XM: WFSStartUp(version range)  (negotiated XFS version stored)
    M->>X: OpenService(logicalName)
    X->>XM: WFSAsyncOpen / WFSOpen(logicalName, hApp, version)
    XM->>SP: open
    SP-->>X: hService + SP version info
    X->>XM: WFSRegister(hService, event classes, pump hWnd)
    loop steady state
        M->>X: GetStatus()
        X->>XM: WFSGetInfo(hService, WFS_INF_xxx_STATUS)
        XM-->>X: WFSRESULT*
        X->>X: Copy to managed model, WFSFreeResult
        X-->>M: Status (typed)
    end
    SP-->>T: WFS_*_EVENT message
    T->>X: Decode event, copy, free
    X-->>M: Event via bounded queue
    M->>X: StopSession()
    X->>XM: WFSDeregister, WFSClose, WFSCleanUp
```

### 7.3 XFS calls used (and not used)

| Used | Purpose |
|---|---|
| `WFSStartUp` / `WFSCleanUp` | Version negotiation, process-level lifecycle |
| `WFSOpen` (and async form) | Open logical service in monitor role |
| `WFSRegister` / `WFSDeregister` | Subscribe to System, Service, User, Execute events |
| `WFSGetInfo` / `WFSAsyncGetInfo` | STATUS, CAPABILITIES, CASH_UNIT_INFO, and similar **information** categories |
| `WFSClose` | Close service |
| `WFSFreeResult`, `WFMFreeBuffer`/`WFMAllocateBuffer` | Memory ownership rules |
| `WFSCreateAppHandle`/`WFSDestroyAppHandle` | Application handle management |

**Not used in production monitoring:** `WFSLock`/`WFSUnlock` and any `WFSExecute`/`WFSAsyncExecute` against hardware. `WFSAsyncExecute` is still implemented in the Phase 4 framework (the brief requires it and diagnostics may need it in future), but it is **disabled by policy** and gated by a compile-time and runtime allow-list that ships empty.

### 7.4 Device class coverage

| XFS class | Canonical interface | Monitored information |
|---|---|---|
| IDC | `ICardReader` | Device state, media/retain bin status, card capture counts, mechanical fault |
| CDM | `ICashDispenser` | Cash units (levels, status, notes counts), shutter, safe door, positions |
| CIM | `ICashRecycler` (with CDM) | Cash-in units, recycle units, bunch/ retract status, cash unit info |
| PTR | `IPrinter` | Paper status (low/out/jammed), toner/ribbon, head, retract |
| PIN | `IPINPad` | Device state, encryption module availability, **no key or PIN data** |
| SIU | `ISIUDevice` | Doors, safe, tamper, vibration, cabinet, operator switch, indicators |
| (CAM/TTU/etc.) | Optional extension | Reported as generic devices |

### 7.5 Threading and memory model (design rules for Phase 4)

1. **Single pump thread** owns the hidden window; XFS messages are posted to it. The pump thread does **only** decode-copy-free-enqueue; no business logic.
2. **Calls are serialized per `hService`** with a per-service gate; different services run in parallel.
3. **No raw pointers escape** the Native layer. `WFSRESULT` is copied into managed immutable records and freed immediately via a `SafeHandle`-wrapped result.
4. **Bounded channel** between pump and monitors (drop policy: never drop System/Service errors; coalesce repetitive status events).
5. **Timeouts everywhere**: every sync XFS call has a watchdog; a hung SP triggers *session recycle* and a `ServiceHung` event rather than hanging the Agent.
6. **Crash containment:** the Agent runs XFS sessions inside a **supervised child worker process** (option decided in Phase 4). A native crash in a vendor SP then takes down the worker, not the whole agent or heartbeat. Recommended default for banking use.
7. **Graceful shutdown** always runs `WFSDeregister → WFSClose → WFSCleanUp` in order.

### 7.6 Error translation

Native `WFS_ERR_*` codes (general and class-specific) are translated into a single exception/result taxonomy: `TransientXfsError` (retry), `DeviceFaultXfsError` (a real hardware finding, not an application error), `ConfigurationXfsError` (bad logical name, version), `ProtocolXfsError` (unexpected structure), and `FatalXfsError` (session recycle). The taxonomy is what the monitors act on, never raw HRESULT-style integers.

### 7.7 XFS version strategy

Negotiate the highest mutual version at `WFSStartUp` (3.x preferred). Structures differ across 2.x/3.x, so each class mapper is **version-aware** and unit-tested with fixtures for each supported version. Unsupported versions degrade to "status only" with a warning event.

---

## 8. Scalability Design

### 8.1 Sizing assumptions (explicit, adjust after D5)

| Parameter | Baseline | Design ceiling |
|---|---|---|
| ATMs | 10,000 | 50,000 |
| Heartbeat interval | 30 s | 30–60 s |
| Heartbeat message rate | ≈ 333/s | ≈ 1,667/s |
| Meaningful events after edge filtering (avg) | 0.5 per ATM per min | 1 per ATM per min |
| Event rate | ≈ 83/s | ≈ 833/s |
| Event rows/day | ≈ 7.2 M | ≈ 72 M |
| Event rows/year (before archiving) | ≈ 2.6 B | ≈ 26 B |
| Reconnect-storm peak (WAN outage recovery) | all ATMs within 2 minutes | |
| Dashboard users | 50 concurrent | 300 |

These are planning numbers, not measurements; Phase 15 includes a load-test plan to replace them.

### 8.2 Scaling levers

```mermaid
flowchart TB
    A["Edge filtering and dedupe<br/>cuts raw XFS chatter 10-100x"] --> B["Batching + compression<br/>per agent"]
    B --> C["Stateless Ingestion nodes<br/>scale out behind LB"]
    C --> D["Bounded in-memory channels<br/>+ batch writers (SqlBulkCopy)"]
    D --> E["SQL Server<br/>partitioned event tables,<br/>columnstore history"]
    C --> F["Redis current-state cache"]
    F --> G["API nodes read cache first"]
    D --> H["SignalR groups + server-side filters<br/>Redis backplane"]
```

1. **Reduce volume at source:** change-only reporting; coalesce repeated identical statuses; poll intervals by class (SIU/doors fast, cash levels slow, firmware very slow); heartbeats are not stored one-per-row (a `Heartbeat` upsert plus sampled history).
2. **Stateless horizontal scale:** Ingestion/API nodes hold no session state other than SignalR connections; agents reconnect to any node.
3. **Reconnect-storm control:** jittered exponential backoff on agents, server-granted *reconnect windows* in `Hello`, and per-node admission limits that return "retry after".
4. **Write path:** hubs enqueue to bounded channels; **batch writers** flush every N events or T ms through bulk inserts; poison-message handling to a quarantine table.
5. **Read model separation (CQRS-lite):** `AtmCurrentState` (one row per ATM, upserted) serves fleet screens; history tables serve trends. Dashboards never aggregate raw events at query time.
6. **Data lifecycle:** monthly (or weekly at the 50K ceiling) partitions on event time; hot (SSD) → warm (columnstore) → cold archive; retention enforced by partition switch, not row deletes (detail in Phase 3).
7. **SignalR scale-out:** Redis backplane; **groups** per region/vendor/site; server-side throttling and coalescing for the Dashboard Hub (e.g. fleet-overview deltas batched at 1 s); hub connection counts split per hub/app pool.
8. **Sharding path (beyond ceiling):** shard by region/bank-entity into independent cells (each with own ingestion + DB), fronted by a federated read API. The ATM identifier includes a cell key from day one so this stays possible.
9. **Regional gateways (optional):** where WAN latency is high, a gateway tier aggregates agents regionally and forwards to the core; same contract, no agent change.

### 8.3 Edge resource budget

The agent is a guest on a revenue-critical machine. Targets (to be validated in Phase 6/8): <1% average CPU, <80 MB working set, bounded disk (outbox cap default 200 MB, log cap default 100 MB), no sustained disk-write spikes during transactions, and a self-throttle if system CPU is above a threshold.

---

## 9. High Availability Design

### 9.1 Targets (proposed, to be confirmed with the business)

| Metric | Monitoring platform target |
|---|---|
| Availability (central platform) | 99.95% |
| RPO | 0 within primary DC; ≤ 30 s to DR |
| RTO | ≤ 5 min in-DC (automatic); ≤ 60 min to DR |
| Data loss tolerance for events | None if the agent outbox survives; ATMs buffer through the outage |

Monitoring is **not** in the transaction path. If ATM360 is down, no customer transaction is affected, which is why the outbox/replay design lets us trade availability against cost sensibly.

### 9.2 HA by tier

```mermaid
flowchart TB
    subgraph Edge["Edge HA"]
        E1["Service Recovery: restart on failure"]
        E2["Watchdog: supervisor + XFS worker process"]
        E3["Durable outbox + resume by sequence"]
        E4["Dual endpoint failover primary/DR FQDN"]
        E5["Self-update with rollback"]
    end
    subgraph App["Application HA"]
        A1["2+ IIS nodes active/active"]
        A2["LB health probes /health/ready"]
        A3["Workers: leader lease, standby takes over"]
    end
    subgraph Data["Data HA"]
        D1["SQL Always On AG: sync in-DC"]
        D2["Async replica in DR"]
        D3["Redis primary+replica+Sentinel"]
    end
    subgraph DR["Disaster Recovery"]
        R1["Warm standby app tier in DR"]
        R2["DNS/GSLB cutover runbook"]
        R3["Quarterly failover test"]
    end
    Edge --> App --> Data --> DR
```

### 9.3 Failure modes and responses

| Failure | Effect | Response |
|---|---|---|
| Agent crash | Monitoring gap on one ATM | Service recovery restarts in seconds; central watchdog flags "silent" after threshold |
| Vendor XFS SP hangs or crashes | Device monitoring blocked | Worker process isolation; session recycle; `ServiceHung` event; heartbeat continues |
| ATM loses network | No live data | Outbox buffers; on recovery, ordered replay; central shows "Offline (silent)" separate from device state |
| One IIS node fails | Reduced capacity | LB removes node; agents reconnect elsewhere (with jitter) |
| Worker leader fails | Alerts/jobs stop | Lease expires (≈30 s); standby acquires `sp_getapplock`/lease row and resumes; alerts idempotent so no duplicates |
| SQL primary fails | Writes blocked | AG automatic failover; writers retry; channels absorb the gap; agents' acks withheld so no loss |
| Redis down | Cache and backplane degraded | API falls back to SQL read model; hubs run per-node until Redis returns; no data loss |
| Primary DC lost | Platform down | DR runbook: promote async replica, start DR app tier, flip DNS; agents fail over to DR endpoint and replay |
| Notification channel down | Alerts undelivered | Circuit breaker; fail over channel order (e.g. Teams → SMS); backlog retried; always visible in Alert Center |
| Poison event | Pipeline stuck | Quarantine table, alert on quarantine growth |

### 9.4 Alert on the alerting system

A **dead-man's switch**: an independent external probe expects a synthetic heartbeat alert end-to-end every few minutes and pages through a separate path if it stops. Otherwise a total outage of ATM360 would be silent.

---

## 10. Security Architecture

### 10.1 Trust zones and data flow

```mermaid
flowchart LR
    subgraph Z1["Zone 1 - ATM (untrusted-ish edge, physically exposed)"]
        AG["Agent<br/>device cert, no secrets beyond cert"]
    end
    subgraph Z2["Zone 2 - DMZ"]
        FW["Firewall / WAF / LB"]
    end
    subgraph Z3["Zone 3 - Application"]
        AH["Agent Hub site<br/>mTLS"]
        AP["API + Dashboard Hub site<br/>JWT"]
        WK["Worker (gMSA)"]
    end
    subgraph Z4["Zone 4 - Data"]
        SQ[("SQL Server<br/>TDE + Always Encrypted columns")]
        RD[("Redis TLS + ACL")]
    end
    subgraph Z5["Zone 5 - Operations"]
        UI["WPF Dashboard<br/>NOC"]
        ID["IdP: AD FS / Entra"]
    end
    AG -->|"mTLS"| FW --> AH
    UI -->|"OIDC login"| ID
    UI -->|"JWT"| FW --> AP
    AH & AP & WK --> SQ
    AH & AP & WK --> RD
```

### 10.2 Controls by layer

| Layer | Control |
|---|---|
| **Agent identity** | Per-ATM X.509 certificate from internal PKI; private key generated on device, non-exportable (TPM-backed where present); short lifetime with auto-renew; revocation checked; server maps thumbprint → ATM ID and rejects any `AtmId` claim that does not match. |
| **Enrollment** | One-time, expiring, single-use token delivered out-of-band; enrollment audited; re-enrollment requires new token. |
| **Transport** | TLS 1.2 minimum (1.3 where OS supports it), modern cipher suites only, HSTS on API, certificate pinning to the bank's issuing CA on the agent. |
| **User identity** | OIDC against the bank IdP; short-lived JWT access tokens; MFA enforced at IdP; no local password store in ATM360. |
| **Authorization** | RBAC roles (e.g. `Viewer`, `Operator`, `Supervisor`, `Administrator`, `Auditor`) plus **scope claims** (region, vendor, site) enforced server-side on every query and every hub group join. |
| **API protection** | Input validation, rate limiting, request size limits, CORS allow-list, anti-forgery not needed for pure bearer API, security headers. |
| **Service accounts** | gMSA for server services; ATM agent runs as a **virtual service account with minimal rights** (read XFS registry/config, write to its own data folder only). Never SYSTEM unless a measured requirement exists. |
| **Data at rest** | SQL TDE; Always Encrypted or column encryption for sensitive config (SMTP credentials, webhook secrets); backups encrypted. Outbox on ATM is encrypted (DPAPI machine scope or TPM-bound key). |
| **Secrets** | No secrets in config files or code; central secrets via DPAPI/Windows credential store or enterprise vault; rotation procedure documented. |
| **Integrity** | Signed agent binaries (Authenticode), signed MSI, signed vendor profiles and config deltas; agent verifies signature before applying updates; SBOM per build. |
| **Audit** | Immutable `AuditLog` (hash-chained rows, append-only permissions): logins, role changes, config changes, alert acknowledgements, profile changes, enrollment events. Forwarded to SIEM. |
| **Logging hygiene** | Serilog destructuring policy and redaction enrichers; allow-list of loggable fields; no PAN, track, PIN, key, or CVV material ever logged. |
| **Supply chain** | Pinned and vetted NuGet feeds, dependency scanning, reproducible builds, protected main branch, mandatory review. |
| **Network** | Outbound-only from ATMs; ATM VLAN egress restricted to the ingestion FQDNs/IPs; IIS sites on separate bindings; DB reachable only from app tier; admin access via PAM/jump host. |

### 10.3 STRIDE summary

| Threat | Example | Mitigation |
|---|---|---|
| **S**poofing | Rogue device impersonates ATM | mTLS device certs, thumbprint-to-ATM binding, revocation |
| **T**ampering | Alter events in transit or in outbox | TLS, signed batches (HMAC with device key), encrypted outbox, server-side sequence checks |
| **R**epudiation | Operator denies silencing alerts | Audit log with user, time, source IP; hash-chain |
| **I**nformation disclosure | Cardholder data leaks into monitoring | Data-minimization allow-list (below), redaction, no card/PIN class commands |
| **D**enial of service | Event flood, reconnect storm | Edge rate limits, server admission control, bounded queues, per-agent quotas |
| **E**levation of privilege | Compromised agent reaches API/DB | Separate site and identity, agent hub methods are ingest-only, no server→agent command channel in v1 |

### 10.4 Data minimization and "do-not-touch" rules (PCI-relevant)

The platform is designed to remain **outside cardholder data scope** as far as possible:

* **No** read-raw-card-data, PIN entry, key management or encryption execute commands are ever issued. The Execute allow-list is empty (§7.3).
* PIN pad monitoring reports **device health only**; no key-related structures are mapped or stored.
* Execute-event payloads are mapped through a **field allow-list** at the edge; unknown fields are dropped, not forwarded.
* Free-text fields (vendor extras) are scanned with PAN/track patterns and redacted before leaving the ATM; a trip of the scanner raises a security event.
* Alignment targets: PCI DSS v4.x requirements for logging, access control and change management; the bank's regulator and ISO 27001 controls. A formal scoping confirmation with the bank's QSA/security team is a Phase 15 gate.

### 10.5 Physical-attack awareness

ATMs are physically accessible. Therefore: the agent assumes the host may be tampered with; certificates are per-device and revocable; a **tamper/door/safe-open** event is both a monitoring item and a security signal, fast-pathed (priority queue, not batched) and never suppressed by flap damping.

---

## 11. Cross-Cutting ATM-Specific Considerations

* **Silent vs faulty:** "ATM silent" (no heartbeat) and "device in error" are different states with different owners (network team vs field engineer). The model keeps them separate.
* **Maintenance windows:** replenishment visits cause legitimate door/safe-open, cassette changes and resets. The platform ingests planned-visit windows to suppress or reclassify, but **tamper outside a window is always critical**.
* **Cash replenishment correlation:** a cash-level jump up is a replenishment, not an anomaly; analytics (Phase 14) rely on this.
* **Offline duration:** many ATMs are offline hours at a time; all logic is event-time based.
* **Time:** ATM clocks drift; store both device time and server receive time.
* **Config management:** vendor profiles, thresholds and poll intervals are centrally versioned and delivered to agents; ATM-local override is audited.
* **Updates on ATMs:** change windows are tightly controlled; the agent supports staged, rollback-safe self-update and is not updated during peak hours/business-defined freeze periods.

---

## 12. Architecture Decision Records (summary)

| ADR | Decision | Alternatives considered | Rationale |
|---|---|---|---|
| 01 | Edge agent on every ATM | Central polling of ATMs; SNMP only | Networks block inbound; XFS is local; edge buffering |
| 02 | Outbound-only mTLS channel | VPN-only, inbound agents | Smallest attack surface |
| 03 | SignalR ingest + REST bulk replay | gRPC, MQTT, Service Bus | Brief mandates SignalR; replay needs idempotent bulk path |
| 04 | CEN/XFS primary, vendor profiles second, adapter code third | Vendor SDKs first | Reduces per-vendor code; profile hot-fixes |
| 05 | Read-only monitoring | Active diagnostics via Execute | Safety and PCI scope; vendor app owns devices |
| 06 | x86 agent, isolated XFS worker process | In-process 64-bit | XFS DLLs are 32-bit; crash containment |
| 07 | SQL Server as system of record; no message broker in v1 | Kafka/RabbitMQ | Volumes fit SQL with batching; `IEventBus` abstraction allows broker later |
| 08 | Redis for cache/backplane | SQL-only | SignalR scale-out; read latency |
| 09 | CQRS-lite read model | Query raw events | Dashboard latency |
| 10 | Partitioned event tables + retention by partition switch | Row deletes | Performance at billions of rows |
| 11 | Two services: Agent (edge) and Worker (central) | One service | Different lifecycles, trust, and resource profiles |
| 12 | Legacy-OS agent kept to the same wire contract | Force OS upgrades | Fleet reality; decided after D2 |

---

## 13. Risks and Mitigations

| # | Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|---|
| R1 | Second XFS client on a service interferes with vendor ATM app | Medium | **High** (customer-facing) | Read-only policy, conservative polling, per-vendor coexistence test, alternative safe data paths, canary rollout, kill-switch config |
| R2 | Vendor SP crash/hang propagates to agent | Medium | High | Isolated XFS worker process, watchdog, timeouts |
| R3 | Vendor documentation/extension gaps (esp. smaller vendors) | High | Medium | Phase 5 discovery spike on real devices, trace capture, Generic adapter fallback, profile-driven fixes |
| R4 | Unsupported runtime (.NET 8 EOS) | **Certain** | Medium–High | D1: move to current LTS |
| R5 | Legacy ATM OS cannot run modern .NET | Medium | High | D2: legacy agent, phased OS upgrade |
| R6 | Event volume larger than estimated | Medium | Medium | Edge filtering, partitioning, load test early (Phase 6/15), cell sharding |
| R7 | Reconnect storm after regional outage | High | Medium | Jitter, admission control, replay rate limits |
| R8 | Cardholder data leaks into logs/events | Low | **Critical** | Allow-lists, redaction, no card/PIN commands, automated tests on payload schemas |
| R9 | Time skew produces false alerts | High | Low–Medium | Dual timestamps, event-time rules, skew compensation |
| R10 | Alert fatigue | High | Medium | Severity matrix, suppression, correlation, flap damping, tuning review |
| R11 | Agent update bricks monitoring fleet-wide | Low | High | Signed staged rollout, rings, automatic rollback |
| R12 | Redis dependency adds ops burden | Medium | Low | Cache is non-authoritative; graceful fallback |
| R13 | Vendor-specific mapping errors produce wrong status | Medium | High | Golden traces, contract tests, "Unknown" is explicit state, shadow-mode period before alerting |
| R14 | Single central worker is SPOF | Low | Medium | Leader lease + standby, idempotent alerting, dead-man's switch |

---

## 14. Proposed Repository Layout (for later phases)

```
ATM360/
├─ docs/architecture/                 # this document and later phase docs
├─ src/
│  ├─ Domain/            ATM360.Domain
│  ├─ Application/       ATM360.Application
│  ├─ Infrastructure/
│  │   ├─ ATM360.Infrastructure.Persistence
│  │   ├─ ATM360.Infrastructure.Messaging
│  │   ├─ ATM360.Infrastructure.Notifications
│  │   └─ ATM360.Infrastructure.Security
│  ├─ Xfs/               XFS.Core  XFS.Contracts  XFS.Native  XFS.Events
│  ├─ Adapters/          Adapters.Dn  .Ncr  .Hyosung  .Grg  .Oki  .Generic
│  ├─ Hosts/             ATM360.Agent  ATM360.Server.Worker  ATM360.Api
│  └─ Desktop/           ATM360.Dashboard (WPF)
├─ tests/                unit, contract, golden-trace, integration, load
├─ db/                   SQL scripts (Phase 3)
└─ deploy/               installers, IIS config, runbooks (Phase 15)
```

---

## 15. Traceability to Later Phases

| Phase | Builds on this document's |
|---|---|
| 2 Domain model | §2 Domain layer, §6.6 capabilities, §11 state separation |
| 3 Database | §8 volumes, partitioning, read model, §10 audit |
| 4 XFS core | §7 (all), D3 bitness, worker isolation |
| 5 Adapter framework | §6 (profiles, detection, factory/strategy) |
| 6 Monitoring engine | §2.3, §7.5, §8.3 |
| 7 Event processing | §4.3–4.6, delivery semantics |
| 8 Windows Service | §3, §9 edge HA, resilience |
| 9 REST API / 10 Dashboard | §2.2 (7–9), §10 authZ |
| 11 Alerting | §4.5, §9.3, §11 |
| 12–14 Health, Ops, Predictive | §6.6 capability-aware scoring, §11 |
| 15 Deployment | §3, §9, §10, §13 |

---

## Approval request

Please confirm:

1. Decisions **D1–D7** in section 0 (especially D1 runtime version and D2 ATM OS baseline), or tell me what to change.
2. Whether I should proceed to **Phase 2 – Domain Model** (entities, value objects, enumerations, UML class diagrams, no SQL).

I will not start Phase 2 until you approve.
