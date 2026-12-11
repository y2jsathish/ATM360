# Phase 17H and 17N: Vynamic View watcher and enterprise integrations

PR 4 of 6. Everything is off by default.

## Enterprise integrations (17N)

New project `ATM360.Integrations`, hosted in the API process when `RemoteOperations:Integrations:Enabled` is true. It sends outbound only.

| Connector | Type | What it does |
|---|---|---|
| Microsoft Teams | `Teams` | Adaptive Card to an incoming webhook or Workflows URL. The URL may be kept in the secret store (`SecretNames:url`). |
| ServiceNow | `ServiceNow` | Table API on `incident`: create (after looking for an open incident with the same `correlation_id`), work-note update, priority raise on escalation, resolve. Bearer token or basic auth. |
| BMC Remedy | `Remedy` | REST (`/api/jwt/login`, `HPD:IncidentInterface_Create`, `HPD:IncidentInterface`): create, note, resolve. **Unverified**, see below. |
| Splunk | `Splunk` | HTTP Event Collector, one event per message. |
| Azure Monitor | `AzureMonitor` | Logs Ingestion API; client-credentials token, cached. Needs endpoint, DCR id, stream. |
| Syslog | `Syslog` | RFC 5424 over UDP or TCP (octet counting). Not encrypted, see below. |
| Email | `Email` | SMTP. |
| Webhook | `Webhook` | Signed JSON (HMAC-SHA256 over `timestamp.body`, same scheme as the alert webhook). |

### What is sent and what feeds it

* **Alerts**: the alert engine's change hook (`IntegrationAlertSink`, which still pushes to the dashboard hub first) publishes *raised* when an alert opens or reopens, *escalated* when its severity goes up, and *resolved* when it resolves. Acknowledgements and occurrence-count changes are not sent. Self-healing escalations and Vynamic View conditions arrive this way because they are alerts too.
* **Remote operations**: the audit sink publishes failed, timed-out and refused commands (*command outcome*) and prohibited-command blocks and emergency-override use (*security*). The audit write is never affected.
* The payload is a small typed record: terminal, region, severity, category, title, summary, correlation id. Text goes through the same redaction used for evidence bundles (card numbers, secrets) and is clipped. No device data, journal content or free-form attributes leave ATM360.

### Ticketing: correlation, escalation, recovery

One ticket per terminal and category per ticket system. The first raise creates it with a root-cause hint; later raises add a note; an escalation adds a note and raises priority; a resolve closes it. The terminal-and-category to ticket map is in memory, so after a restart ServiceNow looks the open incident up by `correlation_id` before creating. Remedy has no such lookup here, so a restart can open a duplicate there.

*Root-cause hint*: for the alert type, an ordered list of **Level 1 read-only** diagnostics commands to run first (for `ServiceStopped`: `services.list`, `services.config.collect`, `logs.collect`). It never suggests a restart. Nothing is run automatically.

### Delivery

One queue and one worker per connector, so a slow system does not delay the others and each connector sees events in order. Temporary failures (timeouts, 408, 425, 429, 5xx) retry with exponential back-off and jitter (default 6 attempts, 5 s to 5 min). Permanent failures (other 4xx, a refused host, a bad address) and exhausted retries go to a bounded dead-letter list. A full queue drops the oldest event and counts it. The same event id is delivered once.

`GET /api/v1/operations/integrations/status` and `/dead-letters` (Supervisor) show counters and failures. They never show addresses or secrets.

### Security

* HTTPS only, no credentials in URLs, **no redirects**, and the host must be in the connector's `AllowedHosts` (exact, or `*.example.com`, which does not match the bare domain or look-alikes). Configuration with an empty allow-list is refused at start-up. The address is checked again on every call.
* Secrets are named in configuration and read from the secret store (configuration backed by environment variables or a vault), never stored in the settings file.
* A connector exception is treated as a temporary failure and cannot stop the others.

### Configuration example

```json
"RemoteOperations": {
  "Integrations": {
    "Enabled": true,
    "Connectors": [
      { "Name": "ops-teams", "Type": "Teams", "Url": "https://prod-00.westeurope.logic.azure.com/workflows/...", "AllowedHosts": ["*.logic.azure.com"], "MinSeverity": "Major" },
      { "Name": "itsm", "Type": "ServiceNow", "Url": "https://bank.service-now.com", "AllowedHosts": ["bank.service-now.com"], "MinSeverity": "Major",
        "SecretNames": { "token": "servicenow-token" }, "Settings": { "assignmentGroup": "ATM Operations", "ci": "" } },
      { "Name": "siem", "Type": "Syslog", "Url": "siem.bank.example", "AllowedHosts": ["siem.bank.example"], "MinSeverity": "Info", "Settings": { "protocol": "tcp", "port": "514" } }
    ]
  }
}
```

Secrets live under `RemoteOperations:Integrations:Secrets:<name>` (for example the environment variable `RemoteOperations__Integrations__Secrets__servicenow-token`).

## Vynamic View (17H)

`VynamicViewWatcher` (agent, off unless `RemoteOperations:Agent:VynamicView:Enabled`) samples the application configured as `VynamicViewComponent` (see PR 3: service, process, loopback health URL, file version and tested range) every 60 s and writes `ConditionRaised` / `ConditionCleared` events to the journal:

* `VynamicViewDown`: not healthy for two samples in a row (a restart in progress does not alert).
* `VynamicViewIncompatible`: file version outside the tested range.

`db/20_VynamicView.sql` adds default alert rules for both, so they flow to tickets and Teams like any alert. The existing allow-listed commands cover the rest: `apps.status`, `services.restart` / `apps.restart` for the hosting service (Level 2, approval), `logs.collect` with the `Vendor` source. **ATM360 calls no Vynamic View API and reads none of its data**: no vendor interface is documented in this repository, so integration is by service, process, optional loopback health URL and version only.

## Verified and not verified

Verified by automated tests (cloud Linux build, stubbed HTTP, SMTP and syslog transports): request shapes of every connector as written here, host and scheme policy, signing, token reuse, ticket create / note / escalate / resolve, one ticket per key, existing-incident reuse, retries, dead letters, ordering, de-duplication, queue overflow, severity and kind filters, redaction, audit feeding (including a failing publisher), event-id stability, configuration validation, and DI wiring of all eight connectors. Vynamic View raise, clear and flap handling is tested with a fake reporter.

**Not verified:**

* No connector has talked to a real Teams, ServiceNow, Remedy, Splunk, Azure Monitor, syslog or SMTP server. Request shapes follow each product's published API from memory and may need field changes on a real instance (especially ServiceNow field names and Remedy forms and status values, which sites customise).
* **BMC Remedy is the least certain.** Test it against a development instance before enabling.
* Syslog is unencrypted (UDP or TCP). Use it only on a trusted management network, or put a TLS forwarder in front.
* Delivery queues, the ticket map and the dead-letter list are in memory: undelivered events are lost if the process stops. A durable outbox is a known gap.
* An alert escalated twice in one change, or a severity that goes down, is not distinguished; acknowledgements are not forwarded.
* `db/20_VynamicView.sql` has not been run against SQL Server. The Vynamic View watcher has never run against a real Vynamic View installation.
