# Phase 20: Remote Operations extension and EJ Management. Phase 1 assessment and design

Status: **proposal, no code or schema changed.** Three decisions are needed before Phase 2 (section 9).
Basis: repository `main` at 861a24c, read on 2026-12-18. Nothing here was run on Windows or SQL Server; `dotnet` was not available in this session.

## 1. Headline findings

1. Most of the control plane already exists (Phase 17): signed command envelopes, allow-list catalogue, risk levels with approvals, hash-chained audit, agent lease/accept/report, evidence upload, service restart, diagnostics, self-healing. Phase 20 should **extend the catalogue and add three new data paths** (file transfer, EJ collection, EJ streaming). It must not rebuild the dispatcher.
2. The existing **ProhibitionGuard blocks the words `card`, `idc`, `cdm`, `cim`, `cassette`, `cash reset`, `pin`, `transaction`, `deposit`, `balance`** in command types, parameter names and parameter values, on server, agent and handler registration, and "nothing can switch it off". A device-reset command for IDC/CDM/CIM cannot pass it today. This is a deliberate security control, so relaxing it is a security-architecture change (section 5, decision 1).
3. The existing model has **three risk levels**; the request has four (Low, Medium, High, Critical). The DB enforces `RiskLevel BETWEEN 1 AND 3` and an approval floor per level. Adding a fourth level is a schema change.
4. There is **no EJ code anywhere**. `Journal.cs` in EventProcessing is the internal event journal, unrelated.
5. The agent keeps replay ids **in memory** and there is **no persisted agent boot identifier**. `LastBootUtc()` is derived from `Environment.TickCount64`, which is not reliable boot evidence. The reboot workflow needs a real boot id (Windows boot time from WMI plus a persisted random id).
6. Open items from the Phase 17 checklist still apply: `db/18-20` never applied to a real SQL Server, agent mTLS never exercised with a real CA, no vendor lab run. New work inherits that risk.

## 2. Existing capability inventory (reuse map)

| Need (request) | Existing component | State | Phase 20 action |
|---|---|---|---|
| Operation id, requester, type, timestamps, state, result, error | `ops.Command`, `CommandRecord`, `CommandState` | Done, tested in memory | Reuse. Add columns for approval status detail and maintenance window (proposal) |
| Approval, separate requester/approver | `ops.CommandApproval`, `Dispatcher.ApproveAsync`, `ApprovalValidity` | Done | Reuse. Add self-approval test for CRITICAL |
| Audit history | `ops.CommandAudit` hash chain, `ops.usp_AppendCommandAudit`, `/operations/audit/verify` | Done | Reuse. Add EJ access audit as new table |
| Signed, time-limited, terminal-bound commands | `Envelope.cs`, `SigningKeyRing`, `ops.SigningKey` | Done | Reuse |
| Agent-initiated delivery, lease, accept, start, complete | `AgentGateway`, `/ingest/commands/*`, `AgentOperations.cs` | Done | Reuse |
| Idempotency | `UX_OpsCommand_Idempotency` | Done | Reuse |
| Per-ATM scope (region, vendor) | `OperatorIdentity`, `CommandAuthorizer` | Done | Reuse; add EJ read permission separate from operate |
| Prohibited capabilities | `ProhibitionGuard` | Done | See decision 1 |
| Read-only diagnostics, redaction | `ATM360.Diagnostics` (`Handlers`, `Probes`, `Redaction`, `Bundle`) | Done, typed probes, no shell | Add the named OS commands as typed probes (section 4) |
| Evidence ATM to server, chain of custody, sha256, signature | `ATM360.CommandGateway/Evidence.cs`, `FileEvidenceStore`, `ops` custody | Done, single POST, size cap `MaxBundleMegabytes` | Basis for ATM-to-server transfer; needs chunking and resume |
| Service restart, allow-list, config read | `ATM360.ServiceManagement` (`ServiceMap`, `ManagedServices`) | Done, tested with fake SCM | Add dependency check, maintenance window, post-verify |
| App restart | `ATM360.AppManagement` | Done | Reuse |
| Operator web screens | `ATM360.Web` has no remote-ops pages; WPF Operations screen exists | Gap | Build Blazor pages |
| Server-to-ATM file push | none | Gap | New |
| EJ discovery, collection, streaming, repository | none | Gap | New |
| Hardware reset | none (and blocked by guard) | Gap | New, gated |
| OS reboot | none | Gap | New |
| Operator auth | `Policies` Viewer/Operator/Supervisor/Administrator, JWT; Entra ID not wired | Partial | Entra ID mapping is a deployment task; DEV token stays DEV only |

## 3. Gap analysis against the 10 required operations

| # | Operation | Mapping | New work |
|---|---|---|---|
| 1 | File transfer | New command types `file.pull` (ATM to server), `file.push` (server to ATM) plus a chunk channel | Chunk protocol, resume, throttle, path policy |
| 2 | Diagnostics | `diag.hostname`, `diag.ipconfig`, `diag.systeminfo`, `diag.sc.query`, `diag.services`, `diag.processes`, `diag.eventlog`, `diag.cim` | Typed handlers, fixed argv, no shell |
| 3 | Service management | existing `services.restart` | Dependencies, maintenance window, verify |
| 4 | ATM app restart | existing `atmapp.restart` (Level 3) | Verify; reuse |
| 5 | Device reset | `device.reset` | Gated, simulation only (section 6) |
| 6 | Reboot | `os.reboot` | New workflow with persisted state machine (section 7) |
| 7 | EJ collection | `ej.collect` + discovery | New |
| 8 | EJ streaming | Dedicated agent-initiated stream, not a command | New |
| 9 | History | `/operations/commands` | Web page |
| 10 | Approval | `/operations/commands/{id}/approve` | Web queue page |

Risk mapping (decision 2): LOW = Level 1; MEDIUM = Level 1 with extra data-egress audit (log/EJ pull, file download); HIGH = Level 2 (service restart, config push, device reset needs Level 3 minimum, see below); CRITICAL = Level 3 (reboot, ATM app restart, customer-service-affecting). Recommended: **do not add a fourth DB level.** Add a `RiskClass` presentation value (Low, Medium, High, Critical) derived from Level plus command type, so the DB constraints and tests stay valid. Device reset and reboot are Level 3 with two approvers and a rule that the requester cannot approve.

## 4. Remote CMD and PowerShell design

No shell. Each catalogue entry maps to a fixed executable and fixed argument list built in code; parameters are enumerated or range-checked (existing `ParamKind`). Example: `diag.eventlog` takes `log` in {System, Application}, `maxEntries` 1..200, `sinceMinutes` 1..1440, and the handler reads the log through the .NET `EventLog`/`EventLogReader` API rather than spawning PowerShell where possible. `Get-CimInstance` takes `class` from a fixed list (Win32_OperatingSystem, Win32_LogicalDisk, Win32_ComputerSystem, Win32_Service). Where a process must be launched (`ipconfig /all`, `systeminfo`, `sc.exe query`), use `ProcessStartInfo` with `UseShellExecute=false`, absolute path from `%SystemRoot%\System32`, no user-supplied arguments, timeout kill, 256 KB output cap, then `Redaction`. Extension point: a new typed handler plus a catalogue entry reviewed in code, as Phase 17 already requires.

## 5. Decisions needed

1. **ProhibitionGuard and hardware reset.** Options: (a) keep the guard intact and implement reset as a framework with simulated adapters whose command type avoids blocked words (for example `device.reset` with `deviceClass` as an opaque enum `D1..D5` mapped agent-side), allowed only because the guard word list is unchanged for values the server sees; (b) add a narrowly scoped, code-reviewed exemption list inside the guard for exactly the strings `device.reset` and the five class names, nothing else; (c) do not implement reset. Recommendation: **(b)**, because (a) hides intent from the guard and reviewers. Either way no physical reset runs until the Diebold Nixdorf specialist signs off.
2. **Risk levels.** Recommended: keep three DB levels, add derived four-value `RiskClass` (section 3).
3. **Schema.** Approve the proposal in `PHASE-20-02-SCHEMA-PROPOSAL.md` before any SQL is written.

## 6. Hardware reset framework (simulation first)

Per device class (IDC, CDM, CIM, PTR, SIU) an adapter exposes: `Capabilities()` from the XFS service-provider capability query (reset support is vendor and SP dependent; unknown means unsupported), `PreconditionCheck()`, `Reset()`, `ValidateAfter()`. Preconditions, all required, any unknown means reject: no active transaction (monitored state), ATM in out-of-service mode, device state known and not busy, no media or cash present where the class can hold it (IDC card in transport, CDM presented notes, CIM escrow), not in maintenance or exchange, approval Level 3 with a valid maintenance window. Post-reset: device status read back by the existing monitor, timeout, result. Adapters ship as `SimulatedResetAdapter` only. The vendor adapters (DN200V first) are stubs that return `NotApproved` until a lab procedure is attached to the repository and a config flag signed by an administrator is set. I will not issue `WFS_CMD_*_RESET` against hardware from this repo during this phase. The existing XFS simulator (`src/Simulator`) is the test target.

## 7. OS reboot workflow

Persisted state machine in SQL (survives agent loss): `Requested, Approved, PreflightPassed, AgentAcknowledged, ShutdownIssued, AgentLost, AgentReturned, BootVerified, ServicesVerified, MonitoringRecovered, Completed | Failed | TimedOut`. Disconnection never advances the state beyond `AgentLost`. `AgentReturned` requires a new `BootId` (Windows `LastBootUpTime` from WMI combined with a random id the agent persists and rotates at startup) different from the one recorded at `ShutdownIssued`. Loop guard: per ATM at most N reboots in a rolling window (default 1 per 24 h), configured in a policy table, no automatic retry, a failed or timed-out reboot blocks further reboots until an administrator clears it. Shutdown via `shutdown.exe /r /t 30 /c` with a fixed comment, called by the agent only after local re-verification of the signed envelope.

## 8. File transfer, EJ collection and streaming design

**Path policy.** Server-defined roots per vendor profile and ATM profile (`ej.roots`, `transfer.roots`) delivered in signed policy, never taken from the request. The agent resolves every path with `Path.GetFullPath`, rejects `..`, UNC, alternate data streams and device names, and rejects any path component that is a reparse point (symbolic link or junction), then re-checks the final handle path after open. Overwrite requires approval and the previous file is kept as `.bak`. Executable extensions (`.exe .dll .msi .ps1 .bat .cmd .sys`) are refused for push unless the command is HIGH with approval and a signed package manifest. Transferred files are never executed.

**Chunk protocol.** Agent-initiated over the existing mTLS ingest site. `POST /ingest/transfers/{id}/chunks?offset=` 1 MiB chunks, each with its SHA-256, server returns the confirmed offset so a resume is `GET /ingest/transfers/{id}` then continue. Final whole-file SHA-256 compared before the atomic rename from `.part`. Disk-space check before start, size cap per profile, bandwidth throttle (token bucket) in agent options, retry with exponential backoff and jitter (existing `Retry.cs`), cancellation via the command state. Push direction: agent pulls chunks from the server with the same offsets.

**EJ collection (mode A).** `ej.discover` lists files under the configured roots with size, timestamps and a fast fingerprint (first 4 KB hash). Incremental collection uses a persisted checkpoint (`file identity, length, last confirmed offset, prefix hash`) to detect append, rotation (identity or prefix hash change) and completion (no growth for a configured quiet period). Source files are opened read-only with share-read and never deleted.

**EJ streaming (mode B).** A separate agent background worker, not an operator command. It tails the file, emits only complete records (a record boundary is vendor-profile configured: line terminator or start-of-transaction marker; an incomplete tail is held back), assigns monotonic sequence numbers, buffers to an encrypted local queue (DPAPI machine scope) when offline with a size cap and a drop-oldest-complete-batch policy that raises an alert, and sends batches with at-least-once delivery and server-side duplicate rejection by `(AtmId, SourceId, Sequence)`. Backpressure via server window size in each ack. Server writes append-only blobs and updates the checkpoint in one step.

**Repository.** Metadata in SQL; content in an encrypted file repository outside the web root (encrypted volume plus per-file AES-256-GCM with a key id; keys from DPAPI/Key Vault abstraction, never in config). Download requires a dedicated `Ej.Read` permission, a reason, and writes `EJAccessAudit`. Search over metadata only. Content search is out of scope until compliance review. Masking: PAN-shaped digit runs are masked at the agent by default before upload (configurable, default on), because EJ routinely carries card data; this needs your compliance team's confirmation before any real customer EJ is collected. DEV validation uses synthetic EJ only.

## 9. Threat model (summary)

| Threat | Control |
|---|---|
| Operator or browser sends arbitrary command | Allow-list catalogue, typed params, guard, agent re-validation |
| Forged or replayed command | ECDSA signature, terminal binding, expiry, command-id replay cache (to be persisted on agent) |
| Self-approval of critical operation | Requester != approver enforced in dispatcher and DB unique constraint plus test |
| Path traversal, symlink escape, overwrite | Server-defined roots, canonicalisation, reparse-point check, `.bak`, approval |
| Malicious package pushed | Executable block, signed manifest, no auto-execute |
| Stolen agent cert | mTLS terminal claim bound to command, rate limits, revocation (no `NoCheck` in production) |
| EJ data leak | Encryption at rest, `Ej.Read`, access audit, masking, not logged |
| Tampering in transit or at rest | SHA-256 per chunk and per file, `ops.CommandAudit` chain, repository file hash verify job |
| Reboot loop or unintended reboot | Persisted state, new BootId evidence, rate policy, no auto retry |
| Unsafe device reset | Preconditions, fail closed on unknown state, simulation only until lab approval |
| Denial of service by transfer | Per-ATM open-command cap, throttle, size caps, queue backpressure |
| Insider reads audit tamper | Hash chain verify endpoint, HMAC key outside DB |

## 10. API contracts (proposed, UserSite `/api/v1`, AgentSite `/ingest`)

UserSite (policy in brackets): `POST /operations/commands` [Operator+] reused with new types; `GET /operations/risk-classes`; `POST /operations/transfers` [Operator], `GET /operations/transfers`, `GET /operations/transfers/{id}`, `POST /operations/transfers/{id}/cancel`; `GET /ej/overview|files|transfers|policies` [Viewer with Ej.Read for content], `GET /ej/files/{id}/download` [Ej.Read + reason], `PUT /ej/policies/{profile}` [Administrator], `POST /ej/files/{id}/verify`; `GET /operations/approvals?state=pending` [Supervisor].
AgentSite: `GET/POST /ingest/transfers/{id}` and `/chunks`, `POST /ingest/ej/batches`, `GET /ingest/ej/policy`, `POST /ingest/ej/checkpoints`, `POST /ingest/boot` (BootId report on startup). All require the Agent policy and the terminal claim, and every path parameter is checked against the certificate's terminal.

## 11. Phase plan (unchanged from request, with dependencies)

P2 security framework (path policy, risk class, self-approval, persisted replay cache, BootId) and P3 diagnostics need no schema change except BootId and replay persistence. P4 to P9 need the approved schema. P10 web needs P2 to P9 APIs. P11 and P12 need a Windows build agent and a SQL Server instance, which this cloud session does not have; they will be written as scripts and a verification guide, and results will be recorded only when someone runs them.

## 12. Known limitations of this assessment

Not read line-by-line: `Dispatcher.cs`, `AgentOperations.cs` beyond headers, WPF Operations view, agent hosting. Vendor EJ paths and record formats are not in the repository; they must come from vendor documentation per profile and are configuration, not code.
