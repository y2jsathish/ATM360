# ATM360 – Phase 8: Windows Service

| | |
|---|---|
| **Phase** | 8 of 15 – Windows Service |
| **Builds on** | Phases 1 to 7 (approved and merged) |
| **Deliverables** | This document; host library [`src/Host/ATM.Agent.Hosting`](../../src/Host/ATM.Agent.Hosting/); 32-bit executable [`src/Host/ATM360.Agent`](../../src/Host/ATM360.Agent/); 41 unit tests in [`tests/ATM.Agent.Tests/`](../../tests/ATM.Agent.Tests/); install, uninstall and publish scripts in [`deploy/windows`](../../deploy/windows/) |
| **Target** | .NET 10, warnings-as-errors, nullable enabled |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK) | **Not** verified here |
|---|---|
| Compiles with zero warnings. 41 new tests pass over five consecutive runs. `dotnet publish -r win-x86` succeeds for the executable. | **The agent has never run as a Windows Service.** There is no Windows machine in this environment. Start, stop, "start pending" timing, and recovery actions under the real service control manager are untested. |
| The complete host is built from configuration and started and stopped with a fake device factory: services start in the intended order, the durable journal is chosen, the heartbeat file goes Running then Stopped, lifecycle events reach the journal, the log file is written. | **The PowerShell scripts were not executed**, not even parsed by PowerShell (none is installed here). Treat them as reviewed drafts and run them on a lab ATM first. |
| Configuration validation, including a case the .NET binder hides (section 4). Command line, exit codes, `--validate-config`, refusal to start on bad configuration. | **Windows Event Log output.** The sink is configured but only runs on Windows, and the source must exist. |
| Health checks against scripted conditions: stalled or stopped processor, drops, journal failures, queue filling, device links, XFS manager states, disk space. | The real XFS manager. On this machine it is reported as unavailable, which is itself a tested health path. |
| Crash detection: a heartbeat left in the Running state is reported by the next start; a clean stop is not. | Behaviour on a real ATM image: antivirus, kiosk lock-down, service account rights, 32-bit runtime availability. |

## 1. What was built

```mermaid
flowchart TB
    subgraph SCM["Windows"]
        S["Service Control Manager<br/>delayed auto-start, recovery actions"]
        EL[("Event Log<br/>Warning and above")]
    end
    subgraph EXE["ATM360.Agent.exe (x86)"]
        M["Main: AgentProgram.RunAsync"]
    end
    subgraph LIB["ATM.Agent.Hosting (AnyCPU)"]
        C["Configuration layers<br/>+ ConfigurationValidator"]
        H["Generic Host<br/>UseWindowsService, Serilog"]
        HM["Health monitor<br/>4 health checks"]
        HB["Heartbeat service<br/>heartbeat.json"]
        LC["Lifecycle service<br/>start, stop, crash detection"]
    end
    subgraph ENG["Phases 4-7"]
        EV["Event engine"]
        MO["Monitoring engine"]
        X["XFS framework"]
    end
    S --> M --> C --> H
    H --> LC & EV & MO & HM & HB
    MO --> X
    MO -->|notifications| EV
    HM -->|AgentHealthChanged| EV
    HB -->|AgentHeartbeat| EV
    LC -->|AgentStarted, AgentStopping, UncleanShutdownDetected| EV
    H -.->|logs| EL
    HB -.->|file| FS[("ProgramData\ATM360<br/>heartbeat.json, logs, journal")]
    EV --> FS
```

Two projects, on purpose. The **library** is AnyCPU and holds everything, so it is testable anywhere. The **executable** is a four-line `Main` that is built for **x86**, because msxfs.dll and most service providers are 32-bit and the Phase 4 structure layouts assume it. Tests reference the library, never the 32-bit executable.

## 2. Start-up and shutdown order

`AddAtm360Agent` registers hosted services in this order. The host starts them in order and stops them in reverse, which is the whole shutdown design:

| # | Service | Start | Stop |
|---|---|---|---|
| 1 | `AgentLifecycleService` | Detects an unclean previous run, announces `AgentStarted`, writes `Running` | **Last:** writes `Stopped` after everything else has finished |
| 2 | `EventProcessor` | Starts the single consumer | Drains the queue, flushes the journal |
| 3 | `MonitoringEventSource` | Subscribes to monitoring changes | Unsubscribes |
| 4 | `DeviceMonitoringService`, `StalenessWorker` | Starts one supervisor per device | **First of the engine:** stops producing |
| 5 | `AgentHealthMonitor` | Runs the health checks on a timer | Stops |
| 6 | `AgentHeartbeatService` | Writes the heartbeat | Stops first |

So at shutdown the heartbeat stops, device monitoring stops producing, the event engine then drains what is left and flushes the journal, and only after that is the clean-stop marker written. At the start of shutdown the lifecycle service submits `AgentStopping`, which is therefore drained and journaled like everything else. The stop budget is `Agent:ShutdownTimeout` (30 s); the engine uses at most `EventProcessing:DrainOnStopTimeout` (10 s) of it.

```mermaid
sequenceDiagram
    participant SCM as Service Control Manager
    participant Host as Generic Host
    participant Life as Lifecycle
    participant Eng as Event engine
    participant Mon as Monitoring
    participant HB as Heartbeat file
    SCM->>Host: Start
    Host->>Life: Start
    Life->>HB: read previous state
    Note over Life: Running means the last run crashed
    Life->>Eng: UncleanShutdownDetected (if so), AgentStarted
    Life->>HB: write Running
    Host->>Eng: Start processor
    Host->>Mon: Start supervisors
    SCM-->>Host: Running
    SCM->>Host: Stop
    Host->>Life: ApplicationStopping, so AgentStopping event
    Host->>Mon: Stop
    Host->>Eng: Stop, drain queue, flush journal
    Host->>Life: Stop
    Life->>HB: write Stopped
```

## 3. Configuration

Layers, later wins:

1. `appsettings.json` next to the executable (shipped defaults).
2. `%ProgramData%\ATM360\appsettings.Local.json` (site settings: agent id, device list). **An upgrade never overwrites it.** An example is in [`deploy/windows/appsettings.Local.example.json`](../../deploy/windows/appsettings.Local.example.json).
3. Environment variables with the `ATM360_` prefix (`ATM360_Agent__AgentId`).
4. Command line, `--Section:Key=value`.

Sections: `Agent` (identity, data directory, heartbeat and health intervals, disk thresholds, shutdown timeout), `Xfs`, `Monitoring` (devices, poll intervals, back-off), `EventProcessing` (queues, dedup window, filter rules, catalogue, journal), and `Serilog` (levels).

Three rules about configuration that I chose deliberately:

* **Execute cannot be enabled from a file.** `Xfs:EnableExecute` is ignored. This agent monitors; a text file must not be able to make it command hardware (Phase 4 decision). Only plain settings (application id, timeouts, library path) are bound.
* **A list given in configuration replaces the built-in default** (filter rules, critical device classes), rather than being appended to it, so a site can remove the default rule.
* **Defaults are safe.** An empty configuration starts an agent with no devices, a durable journal under ProgramData, and a Degraded health status that says so.

## 4. Configuration validation

`ConfigurationValidator` runs before anything starts, collects **every** problem, and the agent refuses to start with exit code 78 if there are any. The same checks run for `ATM360.Agent.exe --validate-config`, which the installer calls before it touches the service. It checks identity, interval and capacity sanity, device entries (required ids, valid classes and vendors, no duplicates), and that the data and journal directories are writable.

**A real hazard found while testing.** The .NET configuration binder silently drops a list entry it cannot convert. A device with `"DeviceClass": "Dispnser"` simply vanished, with no error, and would have been left unmonitored. The validator therefore reads the raw entries, checks names itself, and compares the count it finds with the count that was bound, for devices, filter rules and the catalogue. A test pins this.

## 5. Logging

Serilog, with these defaults: a daily rolling file under `ProgramData\ATM360\logs` (14 files, 50 MB per file), and **Windows Event Log entries for Warning and above** under the source `ATM360 Agent`. The `Serilog` section tunes levels. The event log source must exist before the service runs, because creating it needs administrator rights which the service account should not have; the installer creates it. Failures before the host exists (bad configuration) go to a bootstrap logger writing to the same file and event log. Nothing in the agent logs card data; the event sanitiser from Phase 7 stays the gate for what is stored.

## 6. Health checks

Four checks, run every 30 s by `AgentHealthMonitor`, which keeps the latest report and turns each **change** of overall status into an `AgentHealthChanged` event (Major for Unhealthy, Warning for Degraded, Info on recovery). So a fault in the agent is in the same stream, and later in the same alerting, as a fault in an ATM.

| Check | Healthy | Degraded | Unhealthy |
|---|---|---|---|
| **event-engine** | Processor running and ticking | Queue above 80 percent, or since the last check: events dropped, a journal write failed, an event crashed a stage. Also "starting" for the first 15 s | Processor not running, or silent for 30 s |
| **devices** | All devices readable | Some unreachable, misconfigured or stale, or none configured | No device can be read |
| **xfs** | Manager running, or nothing to start yet | Not started although devices are configured, or calls hung since the last check | Manager not available (for example no msxfs.dll) |
| **journal-storage** | Durable journal with enough free space | In-memory journal, free space under 500 MB, or space unreadable | Under 100 MB free |

Counters are compared **since the previous check**, so a past problem that has stopped does not keep the agent Degraded forever. The 15 s start-up grace exists because the host starts the processor on a background task; without it the first check could report a false Unhealthy while it comes up. There is no HTTP health endpoint yet: the API arrives in Phase 9 and will expose `IAgentStatusProvider` and the health report. Until then the heartbeat file and the Event Log are the interfaces.

## 7. Heartbeat

Every 30 s the heartbeat service writes `heartbeat.json` (atomically: temporary file, then replace) with the agent id, version, process id, state, start time, uptime, overall health, device counts by link state, event engine figures (queue depth, last sequence, drops, journal failures, whether the journal is durable) and XFS manager figures. Every 5 minutes it also writes an `AgentHeartbeat` event, so the server can tell "agent alive but quiet" from "agent gone". The file is for local tools: a watchdog script, a support engineer, or the Phase 9 API.

**Crash detection.** The state in the file is `Running` while the agent lives and `Stopped` only after a clean stop. On start, a previous state of `Running` means the last run ended without a clean stop (crash, kill, power cut), and the agent writes `UncleanShutdownDetected` with the time of the last heartbeat. A reboot where the service was not stopped counts too.

## 8. Resilience and auto-reconnect

Failure is handled at four levels, each by the layer that can handle it best.

| Level | Failure | Handled by |
|---|---|---|
| Call | One XFS call hangs | Phase 4 watchdog abandons it and marks the session faulted |
| Device | Session lost, device offline, provider misconfigured | Phase 6 supervisor: retry, rebuild the session, back off up to a minute, probe slowly when misconfigured. **This is the auto-reconnect.** The XFS manager is started lazily and restarted by the next device open if its start-up failed, so an ATM whose XFS manager comes up late is picked up without a restart |
| Engine | One event crashes a stage, a subscriber throws, a journal write fails | Phase 7 isolates and counts each; the health check turns the counters into Degraded |
| Process | Unhandled exception, deadlock, memory exhaustion | `FatalErrorHandler` logs a Critical entry, flushes the log and lets the process end; the background-service default stops the host on an unhandled error. The service control manager restarts it after 1 minute, then 5, then 15, resetting after a day without failure |

The growing restart delay is the **crash-loop protection**. I considered delaying inside the process, but the service control manager gives a service about 30 s to report running, so a long delay in `Main` would turn into a start failure. The OS recovery actions are the right tool. `failureflag` is set so a non-zero exit (for example 78, invalid configuration) also triggers recovery.

## 9. Installation

```
.\Publish-Atm360Agent.ps1 -SelfContained          # builds win-x86 into .\publish
.\Install-Atm360Agent.ps1 -PackagePath .\publish  # install or upgrade, run as Administrator
.\Uninstall-Atm360Agent.ps1                       # keeps data unless -RemoveData
```

The installer: checks the package, creates `ProgramData\ATM360` and restricts it to SYSTEM, Administrators and the service account, creates the Event Log source, **validates the configuration on a staged copy before changing anything**, stops an existing service, copies files, creates or updates the service (delayed automatic start so it does not race the XFS manager and service providers), sets the recovery actions, starts it, and waits for Running plus a heartbeat file. It is idempotent, so an upgrade is the same command. Default account is LocalSystem; a dedicated account is supported with `-Credential` but must be proven against the XFS manager on the target image.

Exit codes: 0 success, 1 runtime failure, 64 bad command line, 78 invalid configuration.

## 10. Architecture decisions

| # | Decision | Why |
|---|---|---|
| 1 | Library plus thin x86 executable | Everything testable on any machine; only the bitness-sensitive part is 32-bit. |
| 2 | Validate everything before starting, report all problems | One site visit's worth of diagnosis in one message. |
| 3 | Validate raw configuration, not just bound objects | The binder drops bad list entries silently. |
| 4 | Order of registration is the shutdown design | Producers stop before the consumer drains; the clean marker is written last. |
| 5 | Heartbeat file in `Running` until a clean stop | Cheap, dependency-free crash detection. |
| 6 | OS recovery actions for restart back-off | Correct tool; survives the process; fits the 30 s start limit. |
| 7 | Health changes become events | Agent faults flow through the same pipeline and alerting as device faults. |
| 8 | Execute not configurable | Read-only monitoring is a safety property, not a preference. |
| 9 | Site settings in a file the upgrade never touches | Upgrades are safe and repeatable. |

## 11. DN, NCR, Hyosung, GRG, OKI

The host is vendor-neutral. What differs by vendor is carried by the device entries in configuration (`Vendor`, `LogicalName`) and by Phase 5 vendor profiles. Two things I cannot state without a lab: which service account each vendor's XFS stack tolerates (some service providers use per-user resources), and the start order against each vendor's ATM application (hence delayed start and a lazy XFS manager). If a vendor's stack needs the agent to wait for its application, a service dependency can be added to the installer.

## 12. ATM-specific considerations

* **Cold boot.** Delayed automatic start, a lazy XFS manager and the supervisors' back-off mean an ATM whose devices come up in any order is picked up as they appear.
* **Power loss.** The journal repairs its tail (Phase 7), the heartbeat records the unclean end, and nothing depends on state surviving a restart.
* **Small disks.** Log rotation by day and size (14 files), journal retention by age and size, and a disk-space health check.
* **Locked-down images.** Everything the agent writes is under one directory, and the Event Log source is created by the installer, not the service.
* **No console.** Running interactively is supported (`--console` or just run it) for field diagnosis; under the service manager the same binary runs as a service automatically.

## 13. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Untested under the real service control manager | Surprises at the first install | Lab install on one ATM first; scripts are small and readable; every step reports. |
| PowerShell scripts never executed | Script errors | Review and dry-run on a lab machine. Logic is in the agent, not the scripts. |
| 32-bit runtime missing on the image | Service will not start | `-SelfContained` publish includes the runtime. |
| Service account lacks XFS rights | Devices Unreachable | Default LocalSystem; health shows it plainly; test any dedicated account. |
| Event Log source missing | Warnings not in the Event Log, but still in the file | Installer creates it; `--validate-config` does not check it, so the installer does. |
| Heartbeat file on a full disk | Stale heartbeat | The disk check goes Degraded first; a write failure is logged and does not stop the agent. |
| Crash loop | Repeated XFS start-ups | Recovery delays of 1, 5 and 15 minutes. |
| Health check false alarm at start | Noise | 15 s grace, counters compared since the previous check. |
| A wrong `Local.json` after an edit | Agent refuses to start | Exit 78 with every problem listed; the installer validates before replacing the service. |

## 14. Deferred to later phases

SQL persistence of the journal and the server connection (Phases 9 and later); HTTP endpoints for health, status and event history, and SignalR streaming (Phase 9); the dashboard (Phase 10); alert rules and severity matrix (Phase 11); the ATM-level six-category health score (Phase 12); host metrics such as CPU, memory and disk as monitored conditions (Phase 13); code signing of the executable and the installer, and an MSI if you prefer one to the scripts (Phase 15).

## 15. Approval requested

Approve Phase 8 so I can start **Phase 9 – REST API** (ASP.NET Core, SignalR, EF Core on the Phase 3 schema, authentication). The two largest open items are unchanged and both need something only you can provide: the CEN/XFS headers or sample captures (Phase 5 section 9), and a lab ATM on which to run the installer and the agent once under the real service control manager.
