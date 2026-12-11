# Phase 17 diagrams

## Deployment

```mermaid
flowchart LR
  Op[Operator / Supervisor WPF dashboard] -->|HTTPS + JWT, SignalR| API[ATM360 API]
  API --> DB[(SQL Server: ops schema)]
  API --> EV[(Evidence directory)]
  API --> INT[Integrations: Teams, ServiceNow, Remedy, Splunk, Azure Monitor, Syslog, Email, Webhook]
  AG[ATM360 Agent on terminal] -->|outbound mTLS poll| GW[Agent endpoint / Command gateway]
  GW --> DB
  AG --> XFS[Local XFS, services, apps, Vynamic View]
  SIG[(Signing cert)] --> API
  AK[(Audit key file)] --> API
```

## Level 2 approval and execution

```mermaid
sequenceDiagram
  participant O as Operator
  participant A as API
  participant S as Supervisor
  participant G as Gateway
  participant T as Agent
  O->>A: request restart(service)
  A->>A: allow-list + prohibition guard
  A-->>O: Pending
  S->>A: approve
  A->>A: sign envelope, audit link
  T->>G: poll (mTLS)
  G-->>T: signed envelope
  T->>T: verify signature, expiry, replay, guard again
  T->>T: run via ServiceMap
  T->>G: report result + evidence
  G->>A: Completed, audit, notify
```

## Self-healing

```mermaid
sequenceDiagram
  participant T as Agent
  T->>T: detect fault, debounce
  T->>T: kill switch? policy allows? cooldown/limits? idle gate?
  alt allowed and Level 1/2
    T->>T: act, verify
    T->>T: report to journal
  else not allowed or unknown idle
    T->>T: escalate (alert)
  end
```

## Evidence collection

```mermaid
sequenceDiagram
  participant O as Operator
  participant A as API
  participant T as Agent
  O->>A: collect evidence
  A->>T: signed command
  T->>T: gather, redact, ZIP, sign, optional encrypt
  T->>A: upload bundle
  A->>A: verify signature, custody entry, store
```
