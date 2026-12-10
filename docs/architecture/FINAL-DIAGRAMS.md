# ATM360 final architecture, ER and sequence diagrams

Updated for phases 9C, 15A, 15B and 15C. Every diagram was rendered with the Mermaid CLI to confirm it parses.

## System architecture
```mermaid
flowchart TB
  subgraph ATMs[ATM estate]
    AG[ATM360 agent x N<br/>XFS monitoring, outbox, mTLS]
  end
  subgraph AgentSite[IIS agent site: Ingest only]
    IN[Ingest API<br/>atm360_ingest login]
  end
  subgraph UserSite[IIS user site nodes: Api + DashboardHub + engines]
    API[REST API + DashboardHub<br/>atm360_api login]
    ENG[Leader-elected engines: alert, health,<br/>status projection or derivation<br/>atm360_worker login]
  end
  BP[(Live backplane<br/>Redis / RabbitMQ / Azure SignalR)]
  SQL[(SQL Server<br/>core, evt, alr, cfg)]
  OP[Operators: WPF dashboard / browser]
  LAB[Lab tools: vendor certification CLI,<br/>XFS simulator]
  AG -->|HTTPS + client cert| IN
  IN --> SQL
  IN -->|publish pushes| BP
  API --> SQL
  ENG --> SQL
  ENG -->|status changes| API
  API <--> BP
  OP -->|REST + WebSocket| API
  LAB -.-> IN
  LAB -.-> SQL

```

## Entity relationship (core, with the tables added since Phase 3)
Only the columns that matter to the relationships are shown. The full definitions are in `db/03_Core_Tables.sql`, `db/16_StatusProjection.sql` and `db/17_LivePresence.sql`. `DashboardSession` carries a node name only; there is no separate node table.
```mermaid
erDiagram
  ATM ||--o{ ATMDevice : has
  ATMDevice ||--o| DeviceStatus : latest
  ATMDevice ||--o{ CashCassette : holds
  ATM ||--o| Heartbeat : latest
  ATM ||--o| ATMHealth : scored
  ATM ||--o{ HardwareEvents : emits
  ATM ||--o{ Alerts : raises
  ATM ||--o{ ATMStatusHistory : transitions
  DashboardSession }o--|| Node : "reported by"
  ATM {
    int AtmId
    nvarchar TerminalId
    tinyint Connectivity
    tinyint Operational
    tinyint ReportedOperational
    datetime2 StatusSinceUtc
  }
  DeviceStatus {
    int DeviceId
    tinyint State
    nvarchar DetailJson
  }
  ATMStatusHistory {
    bigint HistoryId
    tinyint Operational
    datetime2 ChangedUtc
  }
  DashboardSession {
    nvarchar NodeName
    nvarchar ConnectionId
    nvarchar UserName
    datetime2 LastSeenUtc
  }

```

## Sequence: event to operator
```mermaid
sequenceDiagram
  participant AG as Agent (or simulator)
  participant IN as Ingest API
  participant SQL as SQL Server
  participant EN as Status engine (leader)
  participant BP as Backplane
  participant API as User-site node
  participant OP as Operator
  AG->>IN: POST events (ConditionRaised, AtmStateChanged)
  IN->>SQL: store events, fold device conditions
  IN->>BP: publish EventsAccepted (best effort)
  BP-->>API: deliver to nodes holding subscribers
  API-->>OP: EventsAccepted
  EN->>SQL: every 15 s read facts, calculate device and ATM state
  EN->>SQL: write only changed status + history row
  EN->>API: AtmStatusChanged
  API-->>OP: AtmStatusChanged (region, vendor, alert channels)

```

## Other diagrams, kept next to their phases
| Topic | Where |
|---|---|
| Device and ATM state machines, status projection sequence | `PHASE-9C-STATUS-PROJECTION-ENGINE.md` |
| Live scale-out topology, event path, failover | `PHASE-15A-SIGNALR-SCALE-OUT.md` |
| Certification flow and verdict states | `PHASE-15B-VENDOR-CERTIFICATION.md` |
| Simulator architecture and replay sequence | `PHASE-15C-XFS-SIMULATOR.md` |
| Original solution architecture and domain model | `PHASE-1-SOLUTION-ARCHITECTURE.md`, `PHASE-2-DOMAIN-MODEL.md`, `PHASE-3-DATABASE-DESIGN.md` |
