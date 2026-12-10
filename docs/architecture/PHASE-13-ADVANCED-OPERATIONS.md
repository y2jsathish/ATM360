# ATM360 – Phase 13: Advanced Operations (host monitoring)

| | |
|---|---|
| **Phase** | 13 |
| **Builds on** | Phase 7/8 (agent, journal), 9b (transport), 11 (alerts), 12 (health scoring) |
| **Deliverables** | This document; `db/13_HostOperations.sql`; `src/Host/ATM.Agent.HostMonitor` (probes, conditions, service); `HostSnapshotSender` in `ATM.Agent.Transport`; `HostEndpoints` in the API; health mapping for the new alert types; tests |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10, real SQL Server 2022) | **Not** verified here |
|---|---|
| Whole solution builds without warnings; every test project passes (agent 145, API 135, health 77, alerting 85, and the rest). | **Every Windows-specific path**: registry reads (BIOS, OS name and build, pending reboot, XFS root), `ServiceController`, `GetSystemTimes`, `GlobalMemoryStatusEx`, `Process` lookups. They are written against documented APIs and tested through a fake machine, but never run on Windows. |
| 145 agent tests: parsers, probes against a fake machine (Windows and Linux), each of the 11 conditions both ways, hysteresis, event emission, report timing, sender (ok, refused, transient, unsupported client), DI and configuration validation. A real-machine smoke test runs the Linux probes (`/proc`, `/sys/class/dmi`, `/etc/os-release`). | The **msxfs.dll** location and version resource on real ATM images, and whether the XFS registry root exists on each vendor build. |
| 6 API tests on SQL Server: store, upsert, older snapshot ignored, `core.ATM.OperatingSystem` updated, 403 on another terminal's certificate, 404 unknown ATM, 7 kinds of 400, region scoping, version inventory grouping. | **Intel AMT**: the `MEInfo` output format and the provisioning words differ by ME generation. The parser is tested against sample text only. Nothing connects to the ME. |
| End-to-end: scripted probes, the real collector, tracker and sender, then the real API, the Phase 11 engine and the Phase 12 scorer. A missing XFS manager becomes an alert, the Service score drops, the ATM reads Degraded, and after the reinstall and the 300 s hold the alert resolves and the ATM returns to Healthy 100. | **Vendor BIOS strings** on real DN, NCR, Hyosung, GRG and OKI hardware. **Device firmware** (dispenser, reader) is not collected: only BIOS and ME firmware are. |
| OpenAPI snapshot regenerated: additive only (559 added lines, none removed). `db/13` applies twice cleanly. | **No dashboard screen** for host data. The API returns it; the WPF page is later work. |

## 1. Architecture decisions

| Decision | Why |
|---|---|
| **Read-only, always.** "Remote Management" means *reading* whether AMT and its service are healthy. Nothing is configured, connected to or rebooted. | The platform rule: ATM360 observes. A monitoring agent that can reboot an ATM is a different, much riskier product. |
| **The agent judges, the server stores state.** The agent decides when a condition is raised or cleared and sends `ConditionRaised` / `ConditionCleared` events through the **existing journal**. | The journal is already durable and at-least-once, so conditions raised during a link outage still arrive. Server-side evaluation would have seen only the last snapshot. |
| **Hysteresis in the agent**: a condition is raised after being bad for its delay (CPU 5 min, memory 5, disk 2, service and network 1, reboot 24 h, AMT 10) and cleared after 2 min good. Facts (XFS manager missing, firmware below baseline) are raised at once. | A CPU spike must not page anyone. See the state diagram below. |
| **A probe that cannot read something says so** (`Unavailable` with a reason) and the condition is not judged. It never defaults to healthy, and an unavailable probe never clears a raised condition. | A blind spot reported as "fine" is worse than no monitoring. |
| **Snapshots are latest-only** (`core.HostTelemetry`, one row per ATM, older ones ignored). History lives in the events and alerts. | A snapshot is state. Storing every 5-minute snapshot of every ATM would be a large table nobody reads. |
| **11 conditions become 11 seeded Phase 11 alert rules**, scope `Atm`, with resolve holds. Mapped to health categories: Service (CPU, memory, disk, services, applications, XFS manager, remote management), Network (network down), OS (pending reboot, firmware). | Reuses Phase 11 and 12 unchanged. Operators acknowledge, suppress and report on them like any alert. |
| **No WMI.** Registry, `DriveInfo`, `NetworkInterface`, two P/Invoke calls, `ServiceController`. | WMI is slow, often damaged on hardened ATM images, and its failures are hard to explain. |
| **Off by default** (`HostMonitor:Enabled=false`); empty service and application lists mean "watch nothing". | No surprise behaviour on upgrade; each bank names what matters on its ATMs. |

### Data flow

```mermaid
flowchart LR
  subgraph ATM[Agent on the ATM computer]
    P[Probes<br/>CPU, memory, disks, network, services,<br/>applications, XFS manager, BIOS, OS, AMT]
    C[HostSnapshotCollector<br/>one failing probe = Unavailable]
    E[Condition evaluator<br/>+ tracker with raise/clear delays]
    J[Event journal<br/>ConditionRaised / ConditionCleared]
    S[HostSnapshotSender<br/>latest snapshot only]
  end
  subgraph SRV[ATM360 server]
    IE[POST /ingest/events]
    IH[POST /ingest/host]
    HT[(core.HostTelemetry<br/>latest per ATM)]
    AR[Alert engine Phase 11<br/>Scope Atm rules]
    HS[Health scoring Phase 12<br/>Service, Network, OS]
    RD[GET /atms/id/host<br/>GET /inventory/versions]
  end
  P --> C --> E
  E -->|state changes| J -->|outbox, at least once| IE --> AR --> HS
  C -->|every 5 min or on change| S --> IH --> HT --> RD
  HS --> RD
```

### Condition lifecycle

```mermaid
stateDiagram-v2
  [*] --> Good
  Good --> Bad: probe says bad (start raise timer)
  Bad --> Good: probe says good before raise delay (nothing sent)
  Bad --> Raised: bad for RaiseAfter, send ConditionRaised
  Raised --> Recovering: probe says good (start clear timer)
  Recovering --> Raised: bad again (timer reset)
  Recovering --> Good: good for ClearAfter, send ConditionCleared
  Raised --> Raised: probe unavailable (state kept)
```

## 2. What is monitored

| Item | How (Windows) | How (Linux, for tests and dev) | Condition |
|---|---|---|---|
| CPU | `GetSystemTimes` delta between samples (first sample has no value) | `/proc/stat` | `CpuHigh` at 90% |
| Memory | `GlobalMemoryStatusEx` | `/proc/meminfo` | `MemoryLow` below 10% available |
| Disks | `DriveInfo` fixed drives | same | `DiskLow` (below 10% or 2 GB), `DiskCritical` (below 5% or 512 MB); never both |
| Network | `NetworkInterface`, loopback and tunnels ignored | same | `NetworkDown` when no adapter is up |
| Windows services | `ServiceController` for the configured names; not installed counts as not running | n/a | `ServiceStopped` |
| Applications | process by name from configuration | same | `ApplicationDown` |
| XFS manager | `msxfs.dll` in System32 (or `XfsManagerPath`) and its file version | n/a | `XfsManagerMissing` |
| BIOS | `HKLM\HARDWARE\DESCRIPTION\System\BIOS` | `/sys/class/dmi/id` | version baselines |
| OS and pending reboot | `HKLM\...\Windows NT\CurrentVersion`; three pending-reboot signals | `/etc/os-release` | `PendingReboot` after 24 h |
| Intel AMT | optional `MEInfo` tool (timeout) and the management service (`LMS`) state | n/a | `RemoteManagementDown`, only if `RequireRemoteManagement` |
| Firmware versions | BIOS and ME firmware against configured minimums | n/a | `FirmwareBelowBaseline` |

Versions compare as digit runs, so `1.10.0` is above `1.9.0`; a version with no digits is not judged.

## 3. ATM considerations

- **ATM images are locked down.** Services and applications are named in configuration, not discovered. A name that does not exist reads as "not installed", which is what an operator wants to see.
- **Sampling every 60 s is cheap** (a few registry reads and two native calls); BIOS and AMT are inventory-class and re-read hourly.
- **Link outages**: conditions are journaled and sent in order when the link returns. Snapshots are not queued; the next one replaces the lost one.
- **Pending reboot only matters after 24 hours** because ATMs often wait for a maintenance window.
- **Card data**: snapshots carry names, versions and percentages only. Service and application names are the only free text and are limited to 200 characters.

## 4. Vendor differences

The probes are identical for DN, NCR, Hyosung, GRG and OKI, because the monitored computer is a Windows PC whoever built the cash handling. What differs is the names of the ATM application and XFS service-provider services, the BIOS vendor strings and the baselines that make sense. All of it is configuration (`Services`, `Applications`, `Baselines`, `XfsManagerPath`), not code. None of it was checked on real vendor images.

Recommendation: ship a per-vendor `appsettings` fragment with the vendor's service names (the ATM software, the XFS service providers) and the BIOS minimums the bank's engineers approve.

## 5. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Windows probes behave differently on a real image than on the fakes. | Section 0 says so. Pilot on a few ATMs with `HostMonitor:Enabled=true`; the `host-monitor` health check reports Degraded (never Unhealthy) if sampling stops. |
| A wrong service name pages the bank on every ATM. | Empty lists by default; `Unavailable` is shown instead of a guess; rules can be disabled per row in `alr.AlertRules`. |
| A noisy condition floods alerts. | Raise delays, 2 min clear delay, and Phase 11 grouping and flap handling. |
| MEInfo is slow or hangs. | Optional, hard timeout, process killed, inventory cache of 1 hour. |
| A buggy agent sends nonsense. | Server validation (ranges, lengths, 64 KB, time window); a bad snapshot is refused with 400 and the agent drops it instead of retrying forever. |
| Snapshot lost during an outage. | By design: state, not history. Conditions that changed are in the journal. |

## 6. Provisioning

1. Run `db/13_HostOperations.sql` after `11_Alerting.sql` and `12_HealthScoring.sql` (re-runnable; grants ingest EXEC and worker/API SELECT, adds 11 alert rules if missing).
2. Deploy the new API and agent builds. Phase 12 health mapping needs no setting: the new alert types are in `HealthOptions.CategoryByAlertType` by default.
3. On a pilot ATM set, in the agent's `appsettings.json`:
   `"HostMonitor": { "Enabled": true, "Services": ["<vendor service names>"], "Applications": ["<atm application process>"], "Baselines": [{ "Component": "Bios", "MinVersion": "x.y.z" }] }`
   Optional: `MeInfoToolPath`, `RequireRemoteManagement`, `XfsManagerPath`.
4. Read results: `GET /api/v1/atms/{terminalId}/host` and `GET /api/v1/inventory/versions?kind=bios|amt|xfs-manager|os|agent`.

## 7. Next

Phase 14: predictive analytics (cash-out and paper-out prediction, device failure, recurring faults, MTTR, MTBF, availability, capacity planning).
