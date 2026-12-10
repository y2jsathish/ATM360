# Phase 15A: SignalR scale-out

Status: implemented on branch, see PR. Scope is the dashboard hub only. No change to the ingest protocol or to the REST API other than one additive endpoint.

## 1. What problem this actually solves

1. **Cross-process delivery (needed even with one user node).** The agent site runs with `DashboardHub=false`, so before this phase its notifier was a null object. Events accepted on the agent site never reached a dashboard connected to the user site. A shared channel between the two sites is required for any real deployment, not only for scale.
2. **High availability.** With two or more user nodes behind a load balancer, an operator on node 2 must see what node 1 processed (alerts, status changes).
3. **Scale.** 1,000 concurrent operators is well inside what one modern IIS node holds as WebSocket connections. The scale-out is for resilience and for headroom to 10,000+ ATMs' worth of fan-out, not because one node cannot hold 1,000 sockets. This is an engineering expectation, not a measurement: the load tool in `tools/ATM360.LiveLoad` exists so you can measure it on your hardware.

## 2. Options

| | Redis backplane | Azure SignalR Service | RabbitMQ event hub |
|---|---|---|---|
| How it works | Microsoft's `StackExchangeRedis` hub lifetime manager; every node pub/subs on Redis channels | Clients connect to the Azure service; the app server holds only a server connection | ATM360's own relay over a fanout exchange; each node delivers to its local clients |
| Typical added latency | Sub-millisecond to low milliseconds inside one network | Adds an internet round trip to Azure (tens of ms, region dependent) | Low milliseconds inside one network |
| Operational complexity | Low. One small clustered service. Redis outage degrades cross-node push only | Lowest to run, but moves the client path off your network (firewalls, proxies in bank networks, data residency) | Medium. Custom code (ours), but brokers are often already run for other integration |
| Cost | Infrastructure you run. Small instances are enough since messages are transient | Per-unit monthly fee that scales with connections and messages. Check the [current price list](https://azure.microsoft.com/en-us/pricing/details/signalr-service/) and size units to your peak connections | Infrastructure you run, or a broker already owned |
| Connection capacity | Bounded by user nodes | Offloaded to the service | Bounded by user nodes |
| Vendor/cloud lock-in | None | Azure | None |
| Maintained by | Microsoft | Microsoft | This repository |
| Verified here | Wiring only (host starts, manager type is Redis). No Redis image was reachable from the build environment, so no multi-node delivery test was run | Wiring only (no Azure account) | **Delivery, own-node skip, publish-only node, no-broker fail-fast and automatic recovery after a broker restart were tested against a real RabbitMQ 3.13** |

I have not put dollar figures in the table because they change and I could not obtain a reliable current price from here. Size it with the Azure pricing calculator.

### Recommendation
**Redis backplane** for the default on-premises IIS estate: first-party, smallest moving part, lowest latency, no custom code to own. Use **RabbitMQ** if a broker is already operated and Redis would be a new service. Use **Azure SignalR Service** only if the dashboard is to be internet-facing from Azure and operators' networks allow it. All three are selected by `Live:Backplane`, so the choice can change without code changes.

Because Redis delivery is the recommended path and could not be tested end to end here, **the first pilot should run the multi-node test in section 8 before go-live**.

## 3. Architecture

```mermaid
flowchart LR
  subgraph Agents["Agent site (Ingest only, DashboardHub off)"]
    A1[Agent site node] 
  end
  subgraph Users["User site (Api + DashboardHub + engines)"]
    U1[User node 1]
    U2[User node 2]
  end
  OP1([Operators A]) -- WebSocket --> U1
  OP2([Operators B]) -- WebSocket --> U2
  A1 -- publish --> BP[(Backplane: Redis / RabbitMQ / Azure SignalR)]
  U1 <--> BP
  U2 <--> BP
  U1 --> SQL[(SQL Server)]
  U2 --> SQL
  A1 --> SQL
  U1 -. presence every 30 s .-> SQL

```

### Event path
```mermaid
sequenceDiagram
  participant AG as ATM agent
  participant IN as Agent-site node
  participant BP as Backplane
  participant U1 as User node 1
  participant U2 as User node 2
  participant OP as Operator (on node 2)
  AG->>IN: POST /ingest/events
  IN->>IN: save to SQL, project status
  IN->>BP: publish EventsAccepted to groups atm:T1, region:R, fleet
  BP-->>U1: deliver
  BP-->>U2: deliver
  U2->>OP: EventsAccepted (member of region:R)
  Note over IN,BP: Publish is best effort with a 2 s timeout. A missed push is recovered by the client's resync on reconnect.

```

## 4. What was built

| Piece | Where | Notes |
|---|---|---|
| Options and validation | `Live/LiveOptions.cs` | `Live:Backplane` = None / Redis / AzureSignalR / RabbitMq. Startup fails with a clear message if the chosen backplane lacks settings |
| Connection registry | `Live/ConnectionRegistry.cs` | Node-local map of connection, user and groups. Feeds presence |
| Groups and scope rules | `Live/LiveGroups.cs` | Pure functions: group names, join authorisation, alert channel parser |
| Hub | `Hubs/DashboardHub.cs` | Existing methods unchanged. New: `JoinVendor`, `JoinRegionVendor`, `JoinAlertChannel` |
| Delivery abstraction | `Services/Notifier.cs` | `IHubDelivery` separates "who gets it" from "how it is sent". Notifier unchanged for callers |
| RabbitMQ relay | `Live/RabbitMqRelay.cs` | Fanout, transient, 15 s TTL, exclusive auto-delete queues, publish-only mode for the agent site |
| Presence | `Live/PresenceReporter.cs`, `db/17_LivePresence.sql`, `GET /api/v1/live/presence` | Each node reports its sessions every 30 s. Supervisor-only endpoint. Rows older than 2 min are ignored, so a crashed node disappears by itself |

### Subscriptions and alert channels
| Join | Allowed when |
|---|---|
| `JoinFleet` | Unrestricted scope |
| `JoinRegion(r)` | Scope is region-restricted only (or unrestricted) and includes r |
| `JoinVendor(v)` | Scope is vendor-restricted only (or unrestricted) and includes v |
| `JoinRegionVendor(r, v)` | Scope allows that ATM region and vendor |
| `JoinAlertChannel(c)` | `fleet`, `critical` need unrestricted scope. `region:R`, `vendor:V`, `region:R:vendor:V` follow the rules above |

A group never carries a filter the server cannot apply, so a scope-restricted user cannot receive another region's or vendor's messages through a coarser group. Events go to atm/region/vendor/region+vendor/fleet groups. Alerts additionally go to the alert channels; a Critical alert goes to `alerts:critical`. Alert channels receive alerts only, never events or status changes.

## 5. Failover scenarios

```mermaid
stateDiagram-v2
  [*] --> Healthy
  Healthy --> BackplaneDown: broker or Redis unreachable
  BackplaneDown --> BackplaneDown: each node still serves its own clients, cross-node push is lost
  BackplaneDown --> Healthy: client library reconnects, topology recreated
  Healthy --> NodeLost: user node crashes
  NodeLost --> Healthy: load balancer drops node, clients reconnect to a survivor and resync

```

| Scenario | Behaviour | Operator impact | Recovery |
|---|---|---|---|
| User node crash | Load balancer removes it; its sockets drop; clients auto-reconnect to a survivor and resync from REST | Seconds of staleness | Automatic. Its presence rows age out after 2 min |
| Backplane unreachable | Each node keeps serving its own clients; cross-node pushes are lost (publish times out in 2 s and is counted, never throws into ingest) | Operators on a different node than the source miss pushes; refresh recovers | Automatic on return. RabbitMQ recovery after a broker restart was tested |
| Broker lost its user or vhost | Relay restarts its connection if not recovered within 1 min and logs it | As above | Fix the broker config |
| Azure SignalR outage | Dashboard connections fail; ingest and REST are unaffected | Live view down, REST pages work | Set `Live:Backplane` to Redis or None to fall back |
| Agent site loses the backplane | Ingest still saves; the push is dropped | None on data. Live view delayed until next poll | Automatic |

Design rule: **live push is best effort; SQL is the record.** Nothing in ingest, alerting or status projection waits for the backplane.

## 6. Database change
`db/17_LivePresence.sql` (re-runnable): `core.DashboardSession`, `core.usp_ReportLiveSessions`, grants to `atm360_api`. No change to existing tables.

## 7. Deployment and rollback
See `deploy/live/README.md`. Rollback is configuration only: `Live:Backplane` = `None`, recycle the pool. The schema objects can stay.

## 8. Load-test strategy
Tool: `tools/ATM360.LiveLoad` (connection ramp, join latency, delivery latency, drops and reconnects).

1. **Ramp**: 100, 500, 1,000, 1,500 connections at 50/s. Pass: failed connects under 1%, connect p95 under 2 s.
2. **Join storm**: all clients `JoinFleet` immediately. Pass: join p95 under 1 s.
3. **Steady state with real traffic**: run the 1,000 ATM stress from Phase 15C against the ingest path while 1,000 operators hold `alerts:critical` and region groups. Pass: delivery p95 under 2 s (needs NTP-synced clocks).
4. **Node kill**: stop one user node during step 3. Pass: all its clients reconnected within 30 s; no ingest errors.
5. **Backplane kill**: restart Redis or RabbitMQ during step 3. Pass: ingest error rate unchanged; cross-node delivery resumes within 1 min.
6. **Multi-node Redis check (not run here)**: two user nodes, one operator per node, post an event on node 1, confirm node 2's operator receives it.

The thresholds are proposed acceptance values, not measured results.

## 9. What was and was not verified
Verified in this build environment: scope rules, group naming, options validation, registry, hub joins and alert-channel delivery on a real SQL Server (long-polling harness), presence procedure and reporter, presence endpoint authorisation, backplane wiring (Redis manager is selected, bad settings stop the host), RabbitMQ relay against a real broker including broker restart.
Not verified: Redis delivery across two processes, Azure SignalR service, WebSocket transport through IIS, load at 1,000 real connections, the PowerShell verify script.
