# Phase 17E, 17F, 17G: service management, application management and self-healing

Scope of this change (PR 3 of 6). Everything here is off or inert by default. Nothing in it can touch cash, cards, PINs, EPP keys, transactions or journals.

## What was added

| Project | Phase | Purpose |
|---|---|---|
| `ATM360.ServiceManagement` | 17F | List, inspect and restart named Windows services through the allow-listed commands `services.list`, `services.config.collect`, `services.restart`. |
| `ATM360.AppManagement` | 17G | `apps.status` and `apps.restart`; version checks; a server-side compatibility evaluator. |
| `ATM360.SelfHealing` | 17E | A bounded decision loop (detect, debounce, act, verify, back off, escalate) that can run Level 2 actions the site has pre-authorised. |
| `ATM.Agent.Hosting` (`SelfHealingHost.cs`) | 17E | Self-restart hook, signals, and the reporter that writes healing activity to the event journal. |
| `db/19_SelfHealing.sql` | 17E | Default alert rule `SelfHealingEscalated`. |

No new command types were added to the catalogue. The handlers serve commands that already existed (and already needed Level 1 or Level 2 approval from PR 1).

## Service management

* The operator picks a logical name (`Atm360Worker`, `XfsManager`, ...). The agent maps it to a real Windows service name through `RemoteOperations:Agent:Services:ServiceMap`. An operator can never supply a Windows service name, and an unmapped name cannot be acted on. The map is empty by default, so a freshly enabled agent can restart nothing until the site names its services.
* Restart = stop (45 s timeout), start (45 s timeout), confirm Running, wait `StableFor` (10 s), confirm still Running. A service that will not stop is **not** killed and **not** started again. A service that starts and dies is reported as failed.
* One restart per service at a time. A manual restart and a self-healing restart cannot collide.
* `services.config.collect` reads display name, account, start type, dependencies and the executable. Command-line arguments of the image path are dropped because they can hold connection strings.
* Restarting the agent itself: the command reports "scheduled", then the agent exits with a non-zero code after 5 s. **The service must be configured to restart on failure and to act on stops with errors** (`sc failure ATM360Agent reset= 86400 actions= restart/60000` and `sc failureflag ATM360Agent 1`). Completion is then seen as the next heartbeat. This path has not been exercised on a real service.

## Application management

* Applications are the catalogue's managed applications, configured under `RemoteOperations:Agent:Apps:Applications` with an optional hosting service, process name, executable (for file version), loopback health URL, and minimum and maximum tested version.
* Health URLs must be loopback. The agent never probes another host.
* `apps.restart` works only for applications hosted by a managed service and goes through the service manager. The agent never kills or launches a process by name. There is no remote install, upgrade or file copy.

### Version and compatibility matrix

Each application entry carries `MinVersion` and `MaxVersion`. `apps.status` reports `Compatible`, `TooOld`, `TooNew` or `Unknown`. On the server, `CompatibilityEvaluator` takes rules (component, tested range, optional dependency and its minimum) and the versions an ATM reports, and returns findings. Starting matrix (to be confirmed per site and vendor release):

| Component | Tested range | Needs |
|---|---|---|
| ATM360 agent | current release line | worker on the same release line |
| Vynamic View component | vendor-certified range | recorded per bank and per Vynamic View release |
| Monitoring service | vendor-certified range | none |

### Deployment and rollback strategy (documentation only, nothing automated)

Rings: lab ATM, then a pilot of a few branches, then 10 percent, then the fleet, with at least one business day between rings. Before each ring run `apps.status` fleet-wide and stop on any `TooOld`, `TooNew` or unhealthy result. Rollback is done by the bank's software distribution tool, not by this platform: keep the previous package, restore it, then confirm with `apps.status` and `health.snapshot`.

## Self-healing

### Safety model

1. **Off by default** (`Enabled=false`). It also needs `RemoteOperations:Agent:Enabled`, because it runs the same allow-listed handlers.
2. **Site policy**: `AllowedAutoActions` is empty by default. An action not listed there is never run automatically; the scenario escalates to a person instead. Keys look like `services.restart:Atm360Worker`.
3. **Level 3 never runs automatically.** Configuration validation rejects `middleware.restart` and `atmapp.restart`, and the engine refuses any Level 3 action even if one were injected.
4. **Allow-list and guard**: actions are built from the command catalogue and refused if the type is unknown, Level 3, or trips the prohibition guard.
5. **Idle gate**: an action that could interrupt a customer (restarting `XfsManager`) needs `IIdleGate` to say Idle. The default gate always says Unknown, so such an action escalates instead of running. A real gate has to be supplied by the site integration.
6. **Debounce** (60 s), **verify** (45 s), **cooldown** (10 min), **2 attempts per episode**, **4 actions per hour** per agent.
7. **Kill switch**: `KillSwitch=true`, or create the file named by `KillSwitchFile`. Either stops all action immediately and needs no restart for the file.
8. A detector that throws or a signal that cannot be read never triggers an action.

### Scenarios

| Scenario | Detects | Automatic action (only if policy lists it) |
|---|---|---|
| `ServiceStopped.<name>` | A watched service is Stopped | `services.restart:<name>` (XfsManager needs the idle gate) |
| `ServerUnreachable` | Transport in back-off after 3 failures | none: escalate |
| `NetworkAdapterDown` | No adapter up | none: escalate |
| `MemoryHigh` | Agent working set over threshold | `services.restart:Atm360Agent` (self-restart, see above) |
| `CpuSpike` | CPU over threshold | none: escalate. In this change the CPU signal is not read (null), so this scenario never fires; the host monitor's own `CpuHigh` alert covers CPU. |
| `DiskLow` | System drive free space under threshold | `cleanup:own-files`: deletes old `*.log`, `*.zip`, `*.zip.enc`, `*.tmp` in directories listed in `CleanupDirectories`, top level only, never files the log guard refuses (journals, card, PIN, key, transaction, dump) |
| Agent stopped | Cannot be healed by the agent that is stopped | Rely on the service recovery settings above and on server-side heartbeat alerting. |

### Reporting

Every step is written to the event journal and reaches the server over the normal path: `SelfHealingAction` conditions (informational) for each step, and `SelfHealingEscalated` conditions (alert rule in `db/19`) when a person must act, cleared when the condition goes away. Self-healing runs do not create server-side command records, so they are not in the signed command audit chain; the journal events are their record.

## Configuration example

```json
"RemoteOperations": {
  "Agent": {
    "Services": { "ServiceMap": { "Atm360Worker": "ATM360Worker", "Atm360Agent": "ATM360Agent" } },
    "Apps": { "Applications": { "MonitoringService": { "Service": "MonitoringAgent", "HealthUrl": "http://127.0.0.1:8080/health", "MinVersion": "5.0", "MaxVersion": "5.9" } } },
    "SelfHealing": {
      "Enabled": true,
      "WatchedServices": ["Atm360Worker"],
      "AllowedAutoActions": ["services.restart:Atm360Worker", "cleanup:own-files"],
      "CleanupDirectories": ["C:\\ProgramData\\ATM360\\logs"],
      "KillSwitchFile": "C:\\ProgramData\\ATM360\\self-healing.off"
    }
  }
}
```

## Verified and not verified

Verified by automated tests in this change (cloud Linux build):

* Service restart logic against a fake service manager: order of stop and start, no start after a failed stop, failure when the service dies after starting, unmapped and unmanaged names refused, concurrency lock, self-restart goes through the hook.
* Application status, version verdicts, loopback-only health URLs, restart only via a hosting service, compatibility evaluator.
* The self-healing state machine with a fake clock: debounce, flaps, policy, attempt limit, cooldown, hourly budget, kill switch (setting and file), idle gate (unknown, busy, idle), Level 3 refusal, broken detector, recovery after escalation; cleanup removing only old collectable top-level files.
* Configuration validation, and that the agent host refuses to start self-healing without agent operations.

**Not verified:**

* `WindowsServiceControl` (service control manager and registry), the self-restart exit and the service recovery settings, and `LocalAppProbe` on Windows. They compile but have never run against Windows or a real ATM.
* `db/19_SelfHealing.sql` has not been run against SQL Server.
* No real idle gate exists yet, and CPU and memory thresholds are untuned defaults.
* Behaviour with a real XFS middleware or vendor application is untested.
