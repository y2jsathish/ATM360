# ATM360 – Phase 9b: Agent Transport

| | |
|---|---|
| **Phase** | 9b (added between 9 and 10): the agent-to-server sender that Phase 9's ingest API was waiting for |
| **Builds on** | Phase 8 (agent host, journal) and Phase 9 (REST ingest API, certificate authentication) |
| **Deliverables** | This document; [`src/Host/ATM.Agent.Transport`](../../src/Host/ATM.Agent.Transport/) (outbox sender, heartbeat, certificate loading, health check); wiring in `ATM.Agent.Hosting` and `appsettings.json`; `HeartbeatResult` added to the API contract; 52 new tests |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK, real SQL Server) | **Not** verified here |
|---|---|
| Unit tests (46): options validation, thumbprint cleaning, backoff, checkpoint file, event mapping (numbers match the server's reference names), outbox behaviour for every outcome, heartbeat, health check, certificate loading from a real certificate store, service registration, configuration validator. | **mTLS over a real TLS connection.** Tests present the certificate name through the test harness header, exactly as Phase 9's tests do. The real handshake, the IIS or reverse-proxy client-certificate forwarding, and revocation checking were never exercised. |
| 6 end-to-end tests: the real journal, outbox and HTTP client against the real API and database: delivery with meaning intact, 7 consecutive 503s, two lost answers, restart with a good and with a stale checkpoint, a wrongly provisioned terminal, heartbeat and clock offset. Nothing lost, nothing stored twice. | **The Windows certificate store and the 32-bit agent.** Loading from the store is tested on Linux's `CurrentUser` store only. `LocalMachine\My` permissions for the service account (the private key ACL) are the usual real-world failure and are untested. |
| The OpenAPI snapshot is unchanged; the heartbeat now returns 200 with `ServerUtc` and its test was updated. | **A real outage on a real network.** Slow links, half-open connections, a proxy that answers 200 with an HTML page and certificate renewal during a long run were not simulated. |
| The whole solution builds without warnings. | **Load.** One agent was driven. Hundreds of agents reconnecting after a server restart (a thundering herd) were not; full-jitter backoff is the mitigation but is unmeasured. |

One test in the existing agent host suite (`The_whole_agent_starts_records_its_lifecycle_and_stops_cleanly`) failed once in about four runs during this work and passed on re-runs. It was not touched by this phase and I did not find the cause; treat it as a suspected timing flake until investigated.

## 1. Architecture decisions

| Decision | Why |
|---|---|
| **The journal is the outbox.** The sender reads the Phase 8 journal after a checkpoint and never keeps its own queue. | One source of truth. No second store to corrupt, and no loss window between "journalled" and "queued". |
| **At-least-once delivery, server de-duplicates.** The checkpoint advances only after a 200 answer. | An ATM link drops often. Resending is cheap and safe because Phase 9 ingest is idempotent on (time, ATM, agent sequence). Exactly-once over an unreliable link is not achievable; this is the honest alternative. |
| **Batches halve on 400.** One bad event is isolated in log2(n) attempts, skipped and counted. | A single malformed event must not block the whole queue forever. |
| **401/403/404 are "refused", retried slowly (5 min).** | These need a person (certificate, registration). Hammering the server helps nobody and floods its audit log. |
| **Full-jitter exponential backoff, 1 s to 5 min.** | After a site-wide outage thousands of ATMs would otherwise retry in step. |
| **Journal reset detection.** If the journal's last sequence is below the checkpoint, start again from 1. | The in-memory journal restarts at 1; a stale checkpoint would silently skip every new event. |
| **Disabled by default; certificate loaded lazily and retried each minute.** | An agent without transport still monitors. A certificate installed after the agent starts is picked up without a restart. |
| **Heartbeat returns server time.** The agent estimates its clock offset from the midpoint of the round trip and reports it. | Wrong ATM clocks are a constant source of misleading event ordering. This makes the error visible. |

```mermaid
sequenceDiagram
    participant J as Journal (disk)
    participant O as OutboxService
    participant C as Checkpoint file
    participant S as Server /ingest/events
    O->>C: load last acknowledged sequence
    loop forever
        O->>J: read after checkpoint (batch)
        alt nothing new
            O->>O: wait poll interval
        else events
            O->>S: POST batch
            alt 200
                S-->>O: accepted / duplicates / quarantined
                O->>C: save new checkpoint
            else 5xx, timeout, connection lost
                O->>O: backoff with jitter, same batch again
            else 400
                O->>O: halve batch, find the bad event, skip it
            else 401, 403, 404
                O->>O: state Refused, retry in 5 minutes
            end
        end
    end
```

## 2. State and health

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Sending: events waiting
    Sending --> Idle: 200
    Sending --> Backoff: timeout, 5xx, network
    Backoff --> Sending: wait elapsed
    Sending --> Refused: 401, 403, 404
    Refused --> Sending: retry after 5 min
    Idle --> CertificateProblem: certificate missing, expired, no key
    CertificateProblem --> Idle: certificate fixed
```

| Reported health | When |
|---|---|
| Healthy | Caught up, or draining normally, or a short outage under 5 minutes |
| Degraded | Events waiting with no success for 5 minutes or more; events lost to journal retention; certificate expires within 30 days |
| Unhealthy | Server refuses this agent; certificate missing, expired or without a private key |

## 3. ATM and vendor considerations

- **Vendor independence.** The sender sits above Phase 8's normalised events. DN, NCR, Hyosung, GRG and OKI differences end at the XFS layer; nothing here is vendor-specific.
- **ATM software image constraints.** Many ATM images are 32-bit with an old Windows build. The library uses only the .NET runtime already needed by the agent. TLS 1.2 and 1.3 are allowed; if the image's OS lacks TLS 1.2 the transport cannot work, which is a real field risk on very old estates.
- **Certificate.** Thumbprints copied from the Windows certificate dialog carry an invisible U+200E mark and spaces; both are stripped. The service account needs read access to the private key on `LocalMachine\My`.
- **Bandwidth.** Cellular ATMs pay per megabyte. Batches are plain JSON; compression is not implemented. At 200 events per request this is a candidate for Phase 15 if measurements ask for it.
- **Memory and disk.** The sender holds one batch in memory. Backlog lives in the journal's retention window; events trimmed by retention before delivery are counted as lost and reported in health.

## 4. Risks and mitigations

| Risk | Mitigation | Residual |
|---|---|---|
| Server outage lasts longer than journal retention | Lost count in health; Degraded state | Events are gone. Size retention for the longest expected outage. |
| Crash between server store and checkpoint save | Re-send; server absorbs as duplicates (tested) | None for data; a burst of duplicates is counted. |
| Mis-provisioned terminal id or certificate | Refused state, slow retry, health Unhealthy | Needs a person; no auto-registration exists yet. |
| Agent DeviceId differs from the server's `LogicalName` | Server quarantines the event as unknown device | **Must be provisioned consistently** (see section 5). |
| One malformed event | Halving isolates and skips it | Skipped event stays in the journal but is never delivered. |
| Wrong ATM clock | Offset measured and reported | Server does not yet correct for it. |

## 5. Provisioning requirements (not yet automated)

1. The ATM exists in `core.ATM` with a `TerminalId`.
2. Each device the agent reports has a `core.ATMDevice` row whose `LogicalName` equals the agent's `DeviceId` for it.
3. The client certificate's CN equals `Transport:TerminalId`.
4. Thumbprint, store location and `Transport:Enabled=true` are set in the agent's `appsettings.json`.

## 6. Known gaps

- Events are sent under the configured `TerminalId` regardless of the event's own `AtmId`.
- `DeviceTimeLocal` is not sent (the agent has no configured zone).
- The server stores events but does not yet derive device status, cassette levels or ATM state from them; that worker is later work. Dashboards still show seeded or manually loaded state.
- No payload compression and no registration endpoint.
