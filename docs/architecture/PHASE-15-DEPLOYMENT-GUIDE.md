# Phase 15: Deployment guide

Status: delivered for review. This is the last planned phase. It turns the platform built in Phases 1 to 14 into something an operations team can install, verify, roll out in waves and run. It adds three tested SQL scripts, two server configuration examples, one small code change (certificate revocation mode) and this guide.

## 1. What was verified and what was not

| Item | State | How |
|---|---|---|
| Whole database script sequence 00 to 14 plus 99_Validate on an empty server | Verified | Built a second database from the scripts in documented order. 99_Validate printed no FAIL. 24 alert rules, 4 SQL Agent jobs, 12 future partitions. |
| `deploy/sql/Create-DatabaseUsers.sql` | Verified | Run on SQL Server 2022 (Linux): creates users and role memberships, re-run is harmless, refuses a shared agent-site login, refuses a missing login when `LoginKind=EXISTING`. |
| `deploy/sql/Register-Atms.sql` | Verified | Dry run rolls back, commit inserts, re-run adds nothing, a quoted comma in a field works, a deliberately broken pair of files lists 8 problems and writes nothing. |
| `deploy/sql/Verify-Deployment.sql` | Verified | Run against a populated and a fresh database. Structural checks pass, missing logins fail as designed. |
| Least privilege of the three database roles | Verified | Logged in as real logins. Ingest login: can call the heartbeat, host telemetry and cash procedures, cannot read `alr.Alerts` (error 229). API login: can read the Phase 13 and 14 tables, cannot execute `usp_ReportCashLevels` (229). Worker login: reads what the engines need. |
| Example server configurations bind into `ApiOptions` | Verified | New unit tests (`DeploymentConfigTests`), including "no credentials in the examples". |
| `AgentRevocationMode` option | Verified by unit tests | Parsing and default. The real certificate chain behaviour is not verified (see below). |
| API publish output | Verified | `dotnet publish -c Release` produces `ATM360.Api.dll` and `web.config`. |
| OpenAPI contract | Unchanged | Snapshot test passes without regeneration. |
| IIS and ASP.NET Core Module hosting, client certificate negotiation, real mTLS handshake and revocation | **Not verified** | No Windows or IIS in the build environment. Steps in this guide follow Microsoft's documented behaviour and the Phase 9 design. Treat the pilot as the test. |
| PowerShell scripts (`Publish`, `Install`, `Uninstall`) | **Not verified here** | No PowerShell in the build environment. They were reviewed, not run. Run them on a lab ATM image first. |
| `ATM360.Agent.exe --validate-config` on a real ATM | **Not verified here** | The agent is pinned to 32-bit, so it cannot start in the 64-bit Linux test environment. Its behaviour is covered by the agent unit tests only. |
| SignalR over WebSockets through your load balancer, multiple user-site nodes | **Not verified** | There is no backplane, see section 6. |
| WPF dashboard build and distribution | **Not verified** | Needs Windows. |
| Scale (thousands of ATMs) | **Not verified** | No load test was run. Sizing numbers below are estimates. |

## 2. Architecture decisions

```mermaid
flowchart LR
  subgraph ATMs["ATM estate (per terminal)"]
    AG["ATM360 Agent<br/>32-bit Windows service<br/>client certificate CN = TerminalId"]
  end
  subgraph DMZ["Agent zone"]
    AS["IIS agent site<br/>Features: Ingest only<br/>requires client certificate<br/>login atm360_ingest"]
  end
  subgraph Internal["Internal zone"]
    US["IIS user site<br/>Features: Api + DashboardHub<br/>alert engine + health scoring<br/>login atm360_api / atm360_worker"]
    SQL[("SQL Server 2022<br/>ATM360 database<br/>SQL Agent jobs")]
    IDP["Identity provider<br/>OIDC, JWT"]
    CA["Private CA<br/>issues ATM certificates"]
  end
  OPS["Operations desktops<br/>WPF Dashboard"]
  AG -- "mTLS HTTPS 443" --> AS
  AS --> SQL
  US --> SQL
  OPS -- "HTTPS + SignalR WebSockets" --> US
  OPS -. "sign in" .-> IDP
  US -. "validates tokens" .-> IDP
  CA -. "issues" .-> AG
  CA -. "trusted by" .-> AS
```

Decisions, each with its reason:

1. **One API binary, two IIS sites.** The internet-facing (or ATM-network-facing) site only exposes ingest and holds a database login that can only run the ingest procedures. A compromise of that site cannot read alerts or stored events. The switch is configuration (`Api:Features`), so there is one artifact to build, sign and patch.
2. **Agent identity is a client certificate, user identity is OIDC.** ATMs cannot do interactive sign-in and should not hold shared secrets. Certificates give a per-terminal identity that can be revoked.
3. **TLS terminates on the API site, or passes through.** The certificate chain is evaluated by the site that receives the connection. A reverse proxy that terminates TLS would hide the client certificate. If your network standard demands a proxy, it must be a TCP pass-through, or you must add certificate forwarding, which this platform does not implement.
4. **Windows integrated authentication to SQL Server, no passwords in files.** Connection strings carry no credentials. The example files contain no secrets and a unit test enforces that.
5. **Alert engine and health scoring run inside the user-site process**, leader-elected with a SQL application lock so two nodes never both evaluate rules. The agent site has both disabled.
6. **Database changes are scripts, applied by a DBA, in a documented order.** The platform never alters its own schema at startup.
7. **ATMs are registered, not auto-discovered.** An agent for an unknown terminal is not silently added to the fleet. Registration is a bulk, validated, all-or-nothing script.

### Worker identity (the one real design question)

The alert engine and health scoring use `ConnectionStrings:Worker`, and the code requires it to be a separate string from `ConnectionStrings:Atm360`. A site process has one Windows identity. You therefore have two supported choices:

| Option | Setup | Trade-off |
|---|---|---|
| A. Same Windows identity for both strings (default in the example) | Pass the same login as `-UserSiteLogin` and `-WorkerLogin` to `Create-DatabaseUsers.sql`. The login holds `atm360_api` and `atm360_worker`. | Simple. The user site could write what the worker writes. `Verify-Deployment.sql` reports this as a **WARN**, on purpose. |
| B. A SQL login for the worker string | Create a SQL login yourself, use `LoginKind=EXISTING`, and put its connection string in a machine-level environment variable `ConnectionStrings__Worker` on the user-site server, not in a file. | Strict separation. You now own a secret and its rotation. |

The agent-site login must always be different from the other two. The script refuses to put it in more than one role and `Verify-Deployment.sql` fails if it is.

## 3. Prerequisites and sizing

| Component | Requirement |
|---|---|
| SQL Server | 2022 (Standard or Enterprise). Partitioning and compression are used. SQL Server Agent must run, because 4 maintenance jobs depend on it. Backups are the customer's standard. |
| Database disk | `db/00_Create_Database.sql` pre-allocates about 46 GB of data files plus a 4 GB log. **Edit the sizes, paths and growth to your disk before running it.** File names are fixed, so two ATM360 databases cannot share a server without editing them. |
| Web servers | Windows Server 2022, IIS with WebSocket Protocol and Client Certificate Mapping or "Require SSL / Accept client certificates" features, and the .NET 10 Hosting Bundle. Two small servers are enough for a pilot. A single server can host both sites for a lab. |
| Server certificate | One TLS certificate per site hostname, issued by a CA the ATMs trust. |
| Identity provider | Any OIDC provider that issues JWTs with the claims in section 8. |
| ATM | Windows 7 or later running the vendor's XFS stack. The agent is a 32-bit .NET 10 build. Use the self-contained publish when you cannot install the .NET 10 runtime on ATMs. Expect a larger package and your own patching duty for the runtime. |
| Operations desktops | Windows 10 or later, .NET 10 desktop runtime (or self-contained build) for the WPF dashboard. |

Sizing estimates (not measured): ingest load is dominated by the heartbeat every 30 seconds per ATM, so 5,000 ATMs is about 170 requests per second at peak and well inside one small server. Event and history tables are partitioned monthly and cleaned by the retention job.

## 4. Database deployment

Run as a DBA, in this order, from the `db` folder (see `db/README.md`): `00` to `14`, then `99_Validate.sql`. Scripts 11 to 14 are safe to re-run, so an upgrade is "re-run 11 to 14, then 99". Earlier scripts are first-install only.

Then, from the `deploy/sql` folder, with sqlcmd (`-I` is required, the scripts use quoted identifiers):

```
sqlcmd -S SQLHOST -E -b -I -v DatabaseName=ATM360 LoginKind=WINDOWS ^
  AgentSiteLogin="CORP\svc-atm360-agent$" UserSiteLogin="CORP\svc-atm360-user$" ^
  WorkerLogin="CORP\svc-atm360-user$" -i Create-DatabaseUsers.sql

sqlcmd -S SQLHOST -E -b -I -v DatabaseName=ATM360 -i Verify-Deployment.sql
```

Use group managed service accounts (gMSA) as application pool identities, so there are no passwords to manage. For a worker with a SQL login (option B above) create the login first and use `LoginKind=EXISTING`.

`Verify-Deployment.sql` is read-only. It returns rows of Area, Check, Status (PASS, WARN, FAIL) and Detail, and raises an error if anything FAILs. Run it after install, after every upgrade and daily during the pilot. It checks roles, procedures, seeded alert rules, vendors, future partitions, untrusted constraints, role separation, SQL Agent jobs, and fleet freshness (heartbeats, host data, cash data, quarantine, health scores).

## 5. Server deployment

Publish once: `dotnet publish src/Server/ATM360.Api -c Release -o <folder>`. Copy the output to two folders, one per site. Start from the examples in `deploy/server`:

| File | Site |
|---|---|
| `appsettings.UserSite.example.json` | Features Api and DashboardHub, alert engine and health scoring enabled, OIDC authority and audience set. |
| `appsettings.AgentSite.example.json` | Feature Ingest only, engines disabled, no worker string. |

Copy each to `appsettings.Production.json` in its site folder and edit server names, authority and log folder. Set the environment variable `ASPNETCORE_ENVIRONMENT=Production` on the application pool.

IIS settings:

1. One application pool per site, "No Managed Code", identity = the matching gMSA. Never share the pools.
2. Agent site: SSL setting "Require SSL" and client certificates "Require". The ATMs present the certificate, so the server must ask for it during the handshake.
3. User site: "Require SSL", client certificates "Ignore", WebSocket Protocol feature installed, idle time-out disabled or long, so dashboard connections are not recycled.
4. Install the private CA certificate (and any intermediate) in the web server's `LocalMachine\Root` and `LocalMachine\CA` stores.
5. Health probes: `/health/live` (process is up) and `/health/ready` (database reachable). Both are anonymous. Point the load balancer or monitor at these.
6. Logs: set `Api:LogDirectory`, and grant the pool identity modify rights on that folder only.

**Revocation.** By default the agent certificate chain is checked online (CRL or OCSP). With a private CA whose CRL address is not reachable from the web server, every agent is rejected. The new setting `Api:Auth:AgentRevocationMode` accepts `Online` (default, behaviour unchanged), `Offline` (cached lists only) and `NoCheck`. The app refuses to start with any other value. Prefer publishing a reachable CRL. Use `NoCheck` only as a documented, temporary exception, because it means a stolen ATM certificate cannot be cut off other than by removing the terminal from the database.

## 6. Certificates (PKI)

```mermaid
flowchart TB
  R["Offline root CA"] --> I["Issuing CA (online, private)"]
  I -->|"issues, CN = TerminalId"| C["ATM client certificate<br/>LocalMachine\My, key ACL for service account"]
  I -->|"CA certificate"| T["Server: Trusted Root / Intermediate store"]
  C -->|"TLS client certificate"| H{"Agent site handshake"}
  T --> H
  H -->|"chain valid and not revoked"| P["Subject pattern CN=... gives TerminalId"]
  H -->|"chain invalid or revocation unreachable"| X["401, agent keeps journal and retries"]
  P --> Q{"TerminalId registered in core.ATM"}
  Q -->|yes| OK["Accepted"]
  Q -->|no| N["Events quarantined"]
```

* Certificate subject common name must equal the agent's `Transport:TerminalId` (and `Agent:AgentId`). The server extracts it with `Api:Auth:AgentSubjectPattern` (default `CN=([^,]+)`).
* Key usage: client authentication. Key type: RSA 2048 or ECDSA P-256 (confirm your ATM OS supports it, old Windows images may not support ECDSA in .NET).
* Install in `LocalMachine\My`. Grant the agent service account read on the private key (certlm.msc, Manage Private Keys). A missing ACL is the most common field failure and looks like "no certificate" in the agent log.
* Set `Transport:CertificateThumbprint` in the ATM's local configuration.
* Lifetime 1 to 2 years. Start a renewal tracker 60 days before expiry. The agent journals while it cannot connect (7 days or 1 GB by default, see `EventProcessing`), so a short outage does not lose events, but an expired certificate stops all reporting.
* Ensure ATM clocks are correct: a skewed clock makes a valid certificate look "not yet valid" and also fails the `MaxFutureMinutes` check on events.

## 7. Provisioning ATMs

Registration is data. Prepare two CSV files with a header row, UTF-8, on the SQL Server machine:

* `atms.csv`: `TerminalId,VendorType,Model,Branch,City,Region,Country,Criticality`
* `devices.csv`: `TerminalId,DeviceClass,LogicalName`

Dry run first, then commit:

```
sqlcmd -S SQLHOST -E -b -I -v DatabaseName=ATM360 CsvDirectory="D:\Load\" DryRun=1 "BulkOptions=, CODEPAGE = '65001'" -i Register-Atms.sql
sqlcmd -S SQLHOST -E -b -I -v DatabaseName=ATM360 CsvDirectory="D:\Load\" DryRun=0 "BulkOptions=, CODEPAGE = '65001'" -i Register-Atms.sql
```

The script validates lengths, duplicates, active vendor, region, country, criticality and device class. If anything is wrong it lists every problem and writes nothing. It only adds new ATMs and devices, and re-running it is harmless; it never updates existing rows.

**Device name rule.** The `LogicalName` in `devices.csv` must equal the `DeviceId` the agent reports for that device (`Monitoring:Devices[].DeviceId` in the ATM's local file). Events for devices that do not match are quarantined and visible in the quarantine count of `Verify-Deployment.sql`. Cash reports (Phase 14) create missing dispenser devices on their own.

## 8. Identity provider settings

Dashboard users sign in with OIDC (Microsoft Authentication Library in the WPF client). The token must contain:

| Claim | Meaning |
|---|---|
| `roles` | One or more of `Viewer`, `Operator`, `Supervisor`, `Administrator`, `Auditor` (Phase 9 role mapping). |
| `atm360_region` | Regions the user may see (repeatable). |
| `atm360_vendor` | Vendors the user may see (repeatable). |
| `atm360_scope_all` | `true` for users that see the whole estate. |
| `preferred_username` | Name written to the audit log. |

Set `Api:Auth:Authority` and `Audience` (default `atm360-api`) on the user site, and `Dashboard:ApiBaseUrl` plus the `Auth` section (authority, client id, scopes) in the dashboard's configuration. A user with no scope claim sees no ATMs, by design. When both region and vendor claims are present, both must match. Out-of-scope ATMs answer 404, never 403.

## 9. Agent packaging and installation

On a build machine with the .NET 10 SDK: `deploy/windows/Publish-Atm360Agent.ps1` (add `-SelfContained` when ATMs have no runtime). It produces a win-x86 package with no trimming and no single-file, because configuration binding and Serilog use reflection.

On each ATM (elevated PowerShell): `deploy/windows/Install-Atm360Agent.ps1 -PackagePath <folder>`. It is idempotent: it creates the data folder with restricted rights, copies the files, registers the `ATM360Agent` service with delayed automatic start, sets recovery to restart after 1, 5 and 15 minutes, creates the event log source, and starts the service. Uninstall with `Uninstall-Atm360Agent.ps1`.

Per-ATM configuration is `%ProgramData%\ATM360\appsettings.Local.json`, starting from `deploy/windows/appsettings.Local.example.json`. The settings that make a terminal unique:

| Setting | Value |
|---|---|
| `Agent:AgentId` and `Transport:TerminalId` | The terminal id, equal to the certificate CN and to `core.ATM.TerminalId`. |
| `Transport:Enabled`, `ServerUrl`, `CertificateThumbprint` | `true`, the agent-site URL, thumbprint from section 6. |
| `Monitoring:Devices[]` | One entry per XFS logical service: `DeviceId`, `AtmId`, `DeviceClass`, `LogicalName`, `Vendor`. |
| `HostMonitor:*` | Enabled, service names and applications to watch, vendor baseline. |
| `Xfs:DllPath` (old name `Xfs:LibraryPath`, still read) | Only if the vendor msxfs.dll is not found by discovery. Discovery looks in SysWOW64, System32, `Xfs:CustomVendorPaths`, `Xfs:AdditionalDllPaths` (default `C:\ProBase\bin\msxfs.dll`) and PATH. |

Check before starting: `ATM360.Agent.exe --validate-config`. Exit code 0 means valid, 78 means invalid and the reasons are printed. Configuration order is the package `appsettings.json`, then the local file, then `ATM360_` environment variables, then the command line.

### Vendor differences that matter at install time

| Vendor | Notes |
|---|---|
| Diebold Nixdorf (DN) | Usually one dispenser logical service with many cassettes. Confirm the logical names in the XFS configuration (`CashDispenser1`) before writing `appsettings.Local.json`. |
| NCR | APTRA XFS names are common (`CashDispenser1`, `IDCardReader1`). The example file uses NCR names. |
| Hyosung | Often fewer logical services. Verify the cash unit mapping in the capability report before trusting cash forecasts. |
| GRG | Dual cash modules appear as separate units. Register both in `devices.csv` if the vendor exposes two services. |
| OKI | Check vendor-specific exit codes in the SP configuration. Treat the first week as calibration for alert thresholds. |

These are install-time checks drawn from the Phase 4 to 6 vendor profiles. None was exercised on real hardware.

## 10. Rollout

```mermaid
sequenceDiagram
  autonumber
  participant DBA
  participant SQL as SQL Server
  participant Web as IIS sites
  participant Sec as PKI team
  participant Ops as Rollout team
  participant ATM as Pilot ATMs
  DBA->>SQL: run db scripts 00 to 14 then 99_Validate
  DBA->>SQL: Create-DatabaseUsers.sql
  DBA->>SQL: Verify-Deployment.sql (expect no FAIL)
  Web->>SQL: deploy user site and agent site
  Web->>Web: health/ready on both sites
  Ops->>SQL: Register-Atms.sql dry run then commit
  Sec->>ATM: issue certificate, CN = TerminalId
  Ops->>ATM: Publish and Install agent, validate-config
  ATM->>Web: heartbeats, host data, cash levels
  Ops->>SQL: Verify-Deployment.sql fleet section
  Note over Ops,ATM: pilot of 5 to 10 ATMs for 1 to 2 weeks, then waves
```

* **Lab first.** Install on a lab ATM or test image per vendor model, confirm XFS device names and a full heartbeat to cash path.
* **Pilot** of 5 to 10 ATMs across at least three vendors for one to two weeks. Exit criteria: no FAIL in `Verify-Deployment.sql`, every pilot ATM has a heartbeat under 2 minutes old, host data under 30 minutes, cash data under 30 minutes, quarantine count near zero, and one induced fault (for example a removed receipt paper) reaches the dashboard and raises an alert.
* **Waves** of roughly 5 to 10 percent of the estate, each followed by the same checks, ideally by branch or region so one operations team learns one wave at a time. Do not start the next wave before the quarantine and certificate-failure counts for the last one are explained.
* **Rollback** of an ATM is `Uninstall-Atm360Agent.ps1`. The agent is read-only towards the ATM application (no XFS commands that move cash or change state), so removal does not affect customer transactions.

## 11. Operations

* **Platform monitoring.** Watch `/health/ready`, the SQL Agent job history (partitions, retention, compression, audit chain), disk free on data and log files, and the output of `Verify-Deployment.sql` (schedule it daily and alert on FAIL).
* **Backups.** Full plus log backups with your standard policy. Test a restore into another server name before go-live. The audit log carries a hash chain, verified nightly; a restore must be followed by a manual run of "ATM360 - Verify audit chain".
* **Upgrades.** Back up, stop both sites, re-run `db/11` to `db/14` (re-runnable) and `99_Validate`, deploy the new binaries, start the agent site last, run `Verify-Deployment.sql`. API changes are additive; the contract snapshot test guards that.
* **Agent upgrades.** Publish a new package, run `Install-Atm360Agent.ps1` again over the old one (idempotent). Do it in waves, as for install. The previous package folder is the rollback.
* **Certificate expiry.** Track the expiry date of every ATM certificate and of the server certificates and the CA chain.
* **Time.** Keep ATM and server clocks on the same time source.

## 12. Security hardening checklist

* Agent site in its own network zone, only port 443 from the ATM network, no route from that zone to the user site.
* Separate application pool identities and database logins for the two sites (enforced by the SQL scripts).
* No SQL password or token in any file under source control. Use gMSA or machine environment variables.
* `Encrypt=True;TrustServerCertificate=False` in connection strings, with a real SQL Server certificate.
* `RequireHttpsMetadata` stays `true`. Dashboard users only through the identity provider.
* OpenAPI endpoint stays off in production (`Api:Features:OpenApi=false`).
* The `Atm360` database has no `db_owner`, `db_datareader` or `db_datawriter` members among platform logins (checked by `Verify-Deployment.sql`).
* Log folders are not world-readable. Event payloads may contain terminal and location identifiers.
* The agent never sends card data, PINs or any XFS data from the customer transaction. This is a design rule of Phases 3 to 8 and should be re-confirmed with your PCI assessor for your environment.

## 13. Troubleshooting

| Symptom | Likely cause | What to check |
|---|---|---|
| Agent log: connection fails, no response | Firewall, wrong URL, server certificate not trusted on the ATM | Open the agent-site URL from the ATM, check the server certificate chain on the ATM. |
| Agent log: "no client certificate" | Wrong thumbprint, or key ACL missing for the service account | `certlm.msc`, Manage Private Keys, add the service account. |
| HTTP 401 on ingest | CA not trusted on the server, revocation list unreachable, certificate expired, clock skew | Server event log (Schannel), `AgentRevocationMode`, dates. |
| HTTP 403 or a rejected batch | Certificate CN does not match the terminal id in the request (not exercised against a real handshake) | Compare certificate CN, `Transport:TerminalId`, request payload. |
| HTTP 404 on an ingest URL | Site is the user site, or the Ingest feature is off | `Api:Features` for that site. |
| Everything accepted but ATM not on dashboard | ATM not registered, or the dashboard user has no region or vendor scope | `core.ATM` row, user claims. |
| Quarantine count rising | Device `LogicalName` in the database differs from the agent's `DeviceId` | Compare `devices.csv` with `Monitoring:Devices`. |
| No alerts at all | Alert engine disabled, worker login missing, or another node holds the leader lock | `Alerting:Enabled`, `Verify-Deployment.sql` worker check. |
| Dashboard live updates stop | WebSockets disabled on IIS or the load balancer | Browser or client log shows fallback or disconnects. |
| "no future partition" WARN | SQL Agent not running or partition job failed | SQL Agent history of "ATM360 - Ensure partitions". |

## 14. Known gaps and go-live blockers

These were found while preparing this phase. They are real, they are not hidden, and the first one needs a decision.

1. **Resolved in Phase 16** (see `PHASE-16-STATUS-DERIVATION.md`; run `db/15_StatusDerivation.sql` and enable `StatusDerivation` on the user site). It was a blocker: nothing derived live ATM and device status. The columns `core.ATM.Connectivity`, `Operational`, `StatusSinceUtc` and the table `core.DeviceStatus` are never written by running code. They stay at 0 (Unknown). Heartbeats, host data, cash levels, events, alerts and health scores all work, but the status columns and the fleet summary built on them stay static until something derives them from heartbeats and device state events. `Verify-Deployment.sql` flags ATMs in that state. Recommended fix: one small follow-up phase, a derivation step in the worker, with tests.
2. ATMs are not auto-registered. `Register-Atms.sql` is the supported way.
3. Certificate revocation was hard-coded to "Online" and would reject every agent behind a private CA without a reachable CRL. Fixed in this phase with `AgentRevocationMode` (default unchanged).
4. `db/00_Create_Database.sql` pre-allocates about 46 GB and uses fixed file names. Edit before use.
5. `db/README.md` said "scripts are not re-runnable". Scripts 11 to 14 are; the README now says so.
6. **Resolved in Phase 15A** (see section 18). SignalR had no backplane, so a dashboard only saw pushes made by its own node, and events accepted on the agent site never reached any dashboard. Set `Live:Backplane`.
7. The real mTLS path, IIS hosting, the PowerShell scripts and 32-bit agent on real ATM images have not been exercised. Section 1 lists them. The pilot is the test.
8. One agent test (`The_whole_agent_starts_records_its_lifecycle_and_stops_cleanly`) is timing-sensitive and failed once in a full run, then passed on re-run. It is a test flake, not seen in product code.

## 15. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Certificates mis-issued or expiring | Renewal tracker, pilot includes one renewal drill, expiry visible in operations checklist. |
| Agents overwhelm the agent site after a long outage | Agents journal and send in batches of 200 with rate limit (600 per minute per terminal); stagger service restarts by wave. |
| Disk exhaustion on SQL | Edit file sizes before install, daily `Verify-Deployment.sql`, retention job monitored. |
| Alert noise in the first weeks | Pilot calibration, rules can be tuned per Phase 11 without code changes. |
| Shared login between sites | Blocked by script and verification. |
| Single user-site node is a single point of failure | Acceptable for pilot. Alert engine is leader-elected, so a second node can serve REST traffic, with the SignalR limit in section 14. |

## 16. Files delivered in this phase

* `deploy/sql/Create-DatabaseUsers.sql`
* `deploy/sql/Register-Atms.sql`
* `deploy/sql/Verify-Deployment.sql`
* `deploy/server/appsettings.UserSite.example.json`
* `deploy/server/appsettings.AgentSite.example.json`
* `src/Server/ATM360.Api/ApiOptions.cs`, `Program.cs` (revocation mode)
* `tests/ATM.Api.Tests/DeploymentConfigTests.cs`
* `db/README.md` (re-run note and deployment scripts)
* this guide

## 17. Next step

If you approve, the recommended follow-up is the status derivation described in section 14, item 1. It is the only item that I would call a go-live blocker for the dashboard's status views.

## 18. Addendum: remediation phases 9C, 15A, 15B and 15C

Read this after sections 4 to 6. Nothing here changes the earlier steps; it adds to them.

### 18.1 Database
Re-run in order, after `db/14`: `db/15_StatusDerivation.sql`, `db/16_StatusProjection.sql`, `db/17_LivePresence.sql`, then `db/99_Validate.sql`. All three are re-runnable. `Verify-Deployment.sql` now also checks the status projection procedures, the writer setting and the presence objects.

### 18.2 Choose one status writer (Phase 16 or 9C)
| Setting | Phase 16 sweep | Phase 9C projection engine |
|---|---|---|
| `StatusDerivation:Enabled` | true | false |
| `StatusProjection:Enabled` | false | true |
| `cfg Status.ProjectionEngine` | 0 | 1 |

Both on is refused at startup. The 9C engine uses the tiered critical-device rule (one critical device down is Degraded, two or more Out Of Service). `StatusProjection:Policy=AnyFailureIsOutOfService` restores the older rule. Set the cfg value with `UPDATE cfg.Configuration SET ConfigValue = '1' WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine'` and restart the user site. Roll back by reversing the three settings.

### 18.3 Live scale-out (15A)
Set `Live:Backplane` on **both** sites (Redis, RabbitMq or AzureSignalR). Without it the agent site cannot push to dashboards. Example settings, compose files, secrets handling, load balancer notes and a verify script are in `deploy/live/`. Do the agent site first, then the user-site nodes in one window. Rollback: `Live:Backplane=None`.

### 18.4 Lab tools (15B and 15C)
Neither is deployed to ATMs or production servers. The vendor certification tool runs on a lab or build machine. The simulator runs only against a lab database; its provisioning script writes simulated ATMs and `Provisioning.Cleanup` removes them.

### 18.5 Config files
`deploy/server/appsettings.UserSite.example.json` and `AgentSite.example.json` carry the new `StatusProjection` setting. Merge the `Live` section from `deploy/live/`.

