# Phase 17: Remote operations platform

Status: pull request 1 of 6 (command framework, security, approvals, prohibited-commands control). Later pull requests add diagnostics and evidence, service and application management, self-healing, Vynamic View and enterprise integrations, the dashboard and analytics, and the operator documentation.

**Naming.** The request for this work called it "Phase 16" with sub-phases 16A to 16O. The repository already has a merged Phase 16 (status derivation), so this work is **Phase 17**, with sub-phases **17A to 17O** in the same order as the request (17A control plane, 17B command framework, 17C diagnostics, 17D log collection, 17E self-healing, 17F service management, 17G application management, 17H Vynamic View, 17I evidence, 17J dashboard, 17K security controls, 17L approvals, 17M prohibited commands, 17N integrations, 17O analytics).

## 1. What this pull request delivers, and what it does not

| Item | State | How |
|---|---|---|
| Command allow-list, parameter validation, state machine | Verified | Unit tests (112 in `ATM360.RemoteOperations.Tests`) |
| Prohibited-capability guard and its use on server and agent | Verified | Tests for all 12 prohibited categories, XFS command names, spelling tricks, a signed prohibited command, a tampered store, the emergency override |
| Approvals (one for Level 2, two for Level 3), self-approval block, expiry, emergency override | Verified | Unit tests |
| Signed command envelopes (ECDSA P-256), key rotation, replay refusal | Verified | Unit tests with real keys |
| Hash-chained audit trail, tamper detection | Verified | Unit tests (edit, delete, rewrite without the key) |
| Delivery retry, back-off, leases, timeouts, idempotency | Verified | Unit tests with a fake clock |
| Certificate policy (terminal from subject, dates, revocation list, key size) | Verified | Unit tests with generated certificates |
| `db/18_RemoteOperations.sql` | **Not verified** | No SQL Server in the build environment. Written to the style of scripts 13 to 17; it has not been executed. Run it on a scratch database and then `99_Validate.sql` before anything else. |
| SQL-backed command store, REST endpoints, SignalR hub, agent polling | **Not built yet** | Pull request 1 ships the core and the contracts (`ICommandStore`, `IDeviceDirectory`) with in-memory test implementations. The SQL store and the endpoints arrive with pull request 2, where the first real command (diagnostics) needs them. Until then nothing in the API or agent calls this library. |
| mTLS to a real agent, real ATMs, Windows | **Not verified** | No Windows host, no ATM and no vendor middleware were available. The mutual TLS and certificate-subject handling reuse the Phase 9B code paths that were already in the repository. |

Everything is off by default: `RemoteOperations:Enabled` is false, `EnabledCommandTypes` is empty and `EmergencyOverrideEnabled` is false.

## 2. Control plane (17A)

```mermaid
flowchart LR
  D["Dashboard / API client"] -->|"JWT"| API["ATM360 API<br/>(operations endpoints, PR 2)"]
  API --> GW["Operations gateway<br/>CommandDispatcher + AgentGateway"]
  GW --> DB[("ops.* tables<br/>command queue, approvals, audit chain")]
  AG["ATM360 agent"] -->|"mTLS poll (outbound only)"| GW
  GW -->|"signed envelope"| AG
  AG --> H["Command handlers<br/>(allow-listed types only)"]
  H --> ATM["ATM host"]
```

The agent polls the gateway over mutual TLS and never listens for inbound connections, so the ATM's firewall stays closed to the network. The gateway hands it a signed envelope; the agent verifies it and runs it through a registry of handlers.

Projects in this pull request: `src/RemoteOperations/ATM360.RemoteOperations` (no I/O) and `tests/ATM360.RemoteOperations.Tests`. The names in the request (`CommandGateway`, `Diagnostics`, `SelfHealing`, `ServiceManagement`, `AppManagement`, `Approvals`, `OperationsDashboard`) arrive as namespaces and projects in the pull request that builds each one. Approvals and the gateway are classes in the core library for now, because they share the command record and splitting them before there is a second consumer would add references without adding separation.

### Sequence: a Level 2 restart

```mermaid
sequenceDiagram
  participant Op as Operator (Alice)
  participant API as API / Dispatcher
  participant Sup as Supervisor (Bob)
  participant GW as AgentGateway
  participant AG as Agent
  Op->>API: Submit services.restart {service: Atm360Agent}
  API->>API: guard, allow-list, parameters, role, scope, idempotency
  API-->>Op: Created (Pending, 1 approval needed)
  Sup->>API: Approve
  API->>API: not requester, Supervisor or above, in scope
  AG->>GW: Poll (client certificate = terminal)
  GW->>GW: approvals fresh? guard and catalogue again
  GW-->>AG: Signed envelope (expires in 10 min)
  AG->>AG: signature, terminal, expiry, guard, catalogue, approvals, replay
  AG->>GW: Accept, Start
  AG->>AG: handler runs (restart is never repeated)
  AG->>GW: Complete
  Note over API,GW: every step appended to the hash-chained audit trail
```

## 3. Command framework (17B)

Interfaces: `ICommandDispatcher`, `ICommandHandler`, `ICommandValidator`, `ICommandAuthorizer`, `ICommandAuditService`, plus `ICommandStore` and `IDeviceDirectory`.

* **States:** Pending, Accepted, Executing, Completed, Failed, Canceled, TimedOut. Only forward moves are allowed (`CommandStateMachine`); the four end states have no way out. Approval is a separate condition on a Pending command, so the seven states in the request stay the seven states.
* **Correlation id:** every request carries one (or gets one) and it appears on the command, every audit row and the envelope.
* **Idempotency:** a client key per requester. The same key and the same content returns the same command; the same key with different content is a conflict. A race between two nodes is settled by the store's unique key.
* **Queue and retry:** a command is delivered by lease. If the agent does not accept it before the lease ends, it is offered again after an exponential back-off (15 s doubling to 5 min by default, with jitter), up to `MaxDeliveryAttempts`, then Failed. A command not delivered before `QueueTimeToLive` is TimedOut. A command running longer than its definition's time limit is TimedOut.
* **No automatic re-run of restarts.** Delivery is retried; execution is retried only for commands marked `SafeToRepeat` (read-only collection). A restart that failed is reported as failed and a person decides.
* **Concurrency:** every update is conditional on the record's version, so two nodes cannot both move the same command.
* **Per-ATM limit:** `MaxOpenCommandsPerAtm` (5) stops a runaway script.

## 4. Approvals (17L)

| Level | Examples | Role to request | Approvals |
|---|---|---|---|
| 1 | Collect logs, health snapshot, diagnostics | Operator | none |
| 2 | Restart agent, monitoring service, local application | Operator | 1 Supervisor or above |
| 3 | Restart ATM middleware, restart ATM application | Supervisor | 2 different Supervisors or above |

* The requester cannot approve, and one person cannot approve twice (two-person approval means two people).
* Approvals expire after `ApprovalValidity` (30 minutes). A stale approval does not count at delivery time.
* The signed envelope is the time-limited token: it carries the approvers, expires after `EnvelopeValidity` (10 minutes) and is refused by the agent after that.
* The approval floor is enforced three times: options validation refuses fewer than 1 and 2, the database check constraint refuses a Level 2 or 3 row with fewer, and the agent counts approvers in the envelope again.
* **Emergency override** is off by default. When on, an Administrator other than the requester may release a Level 2 or 3 command with a written reason of at least 20 characters. It is audited as `EmergencyOverride`, shows as such in the envelope, and **never** lifts the allow-list or the prohibition guard (tested). Wiring the override to an alert and to after-the-fact review is part of the alerting work in pull request 4.

## 5. Commands that are never allowed (17M)

The platform must not do any of: cash dispense, cash retract, cash unit manipulation, card capture, card retain, card eject, PIN verification, EPP management, customer transactions, host financial commands, balance inquiry, account transactions.

This is enforced by layers, and the first is **an allow-list, not a deny-list**:

1. **Allow-list.** Only types in `CommandCatalogue` exist. Adding one is a code change that goes through review. Anything else, whatever its name, is refused as unknown. Types must also be listed per site in `EnabledCommandTypes`.
2. **Parameters are declared, not free.** Each command lists its parameters with a kind and, for choices, the allowed values (a service must be one of six names). Undeclared parameters are refused. No free text, path or script ever reaches an agent.
3. **Prohibition guard** (`ProhibitionGuard`) reads the type and every parameter name and value for words that name a prohibited function (cash, dispense, retract, cassette, card, PIN, EPP, key load, transaction, balance, transfer, host financial and the XFS class names CDM, CIM, IDC). Matching is on words after normalising case, separators, full-width letters and invisible characters, plus a few long distinctive words inside run-together text. It blocks and audits (`ProhibitedCommandBlocked`) before a command is stored.
4. **Build-time guard.** Building the catalogue fails if any command type, title, parameter name or allowed value trips the guard. Building the agent's handler registry fails for a handler whose type trips the guard or is not in the catalogue.
5. **Signing-time guard.** The gateway checks again before it signs, so a command altered in the database is failed and audited instead of sent.
6. **Agent-side guard.** The agent checks the signature, then the guard and the catalogue itself. A correctly signed envelope for a prohibited command is still refused (tested), so a compromised gateway or stolen signing key cannot turn the agent into a cash or card tool.
7. **Nothing overrides it.** No role, approval or emergency override applies to the guard.

Known limits, stated plainly: the guard works on names, so it cannot see what a future handler does internally. The control that covers that is review of every addition to the catalogue and the handler registry, plus the rule that handlers do not call XFS command interfaces for the CDM, IDC, PIN or CIM classes. The guard over-blocks on purpose (for example any parameter containing the word "card" or "transaction"); that is the safe side for this list. Read-only status snapshots (cash status, hardware status) are allowed because they only read. Log collection must exclude electronic journal files, which can hold cardholder data; that exclusion belongs in the log collector in pull request 2.

## 6. Security model (17K, part 1)

| Control | Where |
|---|---|
| Authentication, operators | JWT validated by the existing API (`Policies`), role and scope from claims |
| Authentication, agents | Mutual TLS with the existing agent certificate scheme; the terminal id comes from the certificate subject, never the request body |
| Certificate and device validation | `AgentCertificatePolicy`: subject names a terminal, dates, site revocation list, RSA 2048 / EC 256 minimum, renew-soon warning; `MatchesTerminal` ties a request to its own certificate |
| RBAC | Role rank by risk level (`CommandAuthorizer`), same roles as the API |
| ABAC | ATM region and vendor scope (deny by default), ATM active, change freeze, agent state, per-ATM open-command limit |
| Command approval, dual authorization | Section 4 |
| Integrity of commands | ECDSA P-256 signature over a length-prefixed canonical form; agents hold public keys only |
| Key and certificate rotation | Key ids with an overlap period (tested): add the new public key to agents, switch the gateway, retire the old key |
| Replay | Command id remembered by the agent; envelope expiry; gateway lease |
| Audit and tamper detection | `HashChainAuditService`: HMAC chain with a key outside the database, append-only table and procedure, `usp_VerifyCommandAuditLinks`, application-side `VerifyAsync` |
| Least privilege in the database | Script 18 grants and denies per role (no delete anywhere, no direct audit writes) |

The threat model, risk matrix and penetration test checklist are in `docs/architecture/PHASE-17-THREAT-MODEL.md`.

## 7. Configuration

```json
"RemoteOperations": {
  "Enabled": false,
  "EnabledCommandTypes": [],
  "Level2Approvals": 1,
  "Level3Approvals": 2,
  "ApprovalValidity": "00:30:00",
  "QueueTimeToLive": "01:00:00",
  "EnvelopeValidity": "00:10:00",
  "LeaseDuration": "00:01:00",
  "MaxDeliveryAttempts": 5,
  "RetryBaseDelay": "00:00:15",
  "RetryMaxDelay": "00:05:00",
  "MaxOpenCommandsPerAtm": 5,
  "EmergencyOverrideEnabled": false,
  "EmergencyReasonMinimumLength": 20,
  "RespectChangeFreeze": true
}
```

## 8. Delivery plan

1. This pull request: command framework, security, approvals, prohibited-command control, DB script.
2. Diagnostics, log collection, evidence bundles (17C, 17D, 17I), with the SQL store and REST endpoints.
3. Service and application management, self-healing (17E, 17F, 17G).
4. Vynamic View and enterprise integrations (17H, 17N).
5. Dashboard screens and analytics (17J, 17O).
6. Runbooks and guides, diagrams, checklists.
