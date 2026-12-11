# Production server package

Phase 19, PR 4. Purpose: central monitoring. It extends Phase 15 (two IIS sites, three database logins, mutual TLS for ATMs), `deploy/server`, `deploy/live` and the database package. It changes no application code.

## 1. What runs where

The requested "Api, StatusProjection, SignalR, Alerting, RemoteOperations, FleetManagement, Reporting" are **one ATM360.Api publish** with feature switches (architecture doc, section 2). There are two sites, from the same files:

```mermaid
flowchart LR
  ATM["ATMs (mutual TLS)"] --> LBA["Load balancer, TCP pass-through (agent zone)"]
  USR["Dashboard users"] --> LBU["Load balancer, TCP pass-through (internal zone)"]
  LBA --> A1["Agent site node(s): Ingest only"]
  LBU --> U1["User site node 1: API, SignalR hub, alerting, health, status projection, remote operations, fleet, reporting"]
  LBU --> U2["User site node 2 (same)"]
  A1 --> SQL[("SQL Server 2022 availability group, listener")]
  U1 --> SQL
  U2 --> SQL
  U1 --- R[("Redis backplane")]
  U2 --- R
  A1 --- R
```

| Site | Features (`Api:Features`) | Engines | Database login |
|---|---|---|---|
| User site | Api, DashboardHub | Alerting, health scoring, status projection (one leader at a time, chosen by a SQL application lock), plus remote operations and fleet management when you enable them | `atm360_api` and `atm360_worker` |
| Agent site | Ingest only | all off | `atm360_ingest` only |

## 2. What is in the package

`ATM360-server-<version>\` (built by `Publish-Atm360Server.ps1`): `app\` (the publish, win-x64), `scripts\` (below plus the two example appsettings files), `environments\` (lab, uat, production parameter files), `lb\haproxy.cfg.example`, `redis\redis.conf.example`, `sql\` (SQL Server setup and backups), `database\` (the database package from PR 1), `deploy-sql\`, `live\` (existing backplane examples), `VERSION`, `SHA256SUMS.txt`.

| Script | Purpose |
|---|---|
| `Install-Atm360Server.ps1` | IIS install or upgrade of one node, idempotent, with release folders. `-DryRun` first |
| `Rollback-Atm360Server.ps1` | Points a site back at the previous release folder |
| `Verify-Atm360Server.ps1` | Hardening and health check. `-ConfigOnly` works anywhere. Exit 0 or 1 |
| `Set-TlsHardening.ps1` | Disables SSL 3.0, TLS 1.0 and 1.1 (machine-wide, optional, separate on purpose) |
| `Test-Restore.ps1` | Restores the newest full backup into a scratch database, `DBCC CHECKDB`, audit-chain check, drop |
| `sql\Configure-SqlServer.sql`, `sql\Create-BackupJobs.sql` | Instance and database settings; the backup jobs |

## 3. IIS deployment

Per node, as administrator, after the database exists and certificates are installed:

```powershell
# edit environments\production.parameters.json first (server names, OIDC authority); placeholders are refused
.\Install-Atm360Server.ps1 -PackagePath D:\drop\ATM360-server-1.0.0 -Site User -Environment Production `
    -ParametersFile ..\environments\production.parameters.json -UserHost atm360.bank.example -UserCertThumbprint <40 hex> -UserPoolIdentity 'CORP\svc-atm360-user$' -DryRun
```

What it does, in order: **validates the generated site configuration against the production rules and stops before any change if one fails**; installs the IIS features (WebSockets, certificate authentication, logging, filtering) and checks for the ASP.NET Core Hosting Bundle; creates an immutable `releases\<version>` folder and keeps the settings in `config\` outside it; creates a "No Managed Code" pool per site that runs as a **gMSA** (the two sites must differ), AlwaysRunning, idle time-out off on the user site, `ASPNETCORE_ENVIRONMENT=Production`; binds HTTPS only with the certificate; sets SSL flags (agent site: require client certificate; user site: SSL, no client certificate); enables WebSockets; removes `X-Powered-By`, adds HSTS; recycles; keeps the last three releases.

The configuration it writes is built from the existing `appsettings.*.example.json` files and the parameters file. It contains no password and no Redis connection string: connection strings use Windows integrated authentication, and the Redis connection string (it carries a password) must be set as the machine environment variable `Live__Redis__ConnectionString` from your vault.

Rollback of the files: `Rollback-Atm360Server.ps1 -Site User` (path change and recycle). The database is not rolled back with it, because upgrade scripts only add objects and the previous release runs against the new schema.

## 4. Windows service deployment: not offered, and why

ATM360.Api is an ASP.NET Core web application. It does not call `AddWindowsService`, so `sc create` on it would produce a service that fails to start. Choices:

| Option | Verdict |
|---|---|
| IIS (this package) | Recommended and the only supported host. It is what Phase 15 designed, and the pool identity, SSL negotiation and recycling are handled by IIS |
| Windows service for the Api | Needs a small code change (`UseWindowsService`, Kestrel endpoint and certificate configuration, client-certificate mode) plus its own security review. **Not made in Phase 19.** Say if you want it |
| Third-party service wrapper (NSSM, WinSW) around `dotnet ATM360.Api.dll` | Possible, unsupported here, untested, and it moves TLS and client-certificate handling to Kestrel configuration |

The **Windows services that Phase 19 does install** are the Agent on ATMs (PR 3). Status projection, alerting and SignalR are hosted services inside the user site process.

## 5. Load balancer

- **TCP pass-through (layer 4), always, for the agent site.** The site must see the ATM's client certificate. A load balancer that terminates TLS hides it, and ATM360 has no certificate forwarding. An application gateway or layer 7 balancer is therefore not usable in front of the agent site. For the user site, pass-through is also the simplest choice (WebSockets, no certificate re-issue).
- Idle timeout at least 120 s (the hub keep-alive is 15 s); allow long-lived connections (WebSockets).
- No sticky sessions are needed for WebSockets. Use least connections.
- Health probe: user site `/health/ready` (anonymous). The agent site requires a client certificate even for `/health`, so either probe with a certificate from the same CA (for example `CN=LB-PROBE`, key kept on the balancer) or use a plain TCP check, which proves only that the port answers.
- Agent site in its own network zone with its own virtual address; only 443 from the ATM network; no route from that zone to the user site.
- `lb\haproxy.cfg.example` is a starting point. Equivalents: F5 (Standard virtual server, no SSL profile), Azure Load Balancer or AWS NLB (not Application Gateway or ALB), NGINX `stream`.

## 6. Redis backplane

Needed as soon as there is more than one user-site node (and the agent site publishes through it). `Verify-Atm360Server.ps1 -MultiNode` fails a configuration with two nodes and no backplane.

- Redis does not run on Windows Server: use Linux hosts, a managed service, or a compatible server. `redis\redis.conf.example`: TLS on 6380, plain port off, password in a root-only include, no persistence (publish/subscribe only), `noeviction`, dangerous commands renamed.
- Connection string via the machine environment variable (see section 3), with `ssl=true,abortConnect=false`. For Sentinel add `serviceName=<name>`.
- **Failure behaviour (Phase 15A):** if Redis is down each node still serves its own dashboard clients; cross-node push is lost until it returns. Ingest and REST are unaffected. Alternatives: Azure SignalR Service or RabbitMQ (`deploy/live`).

## 7. SQL Server setup

1. SQL Server 2022 Standard or Enterprise, SQL Agent running. Separate volumes for data, log, backups. Size per Phase 15, section 3; the database script pre-allocates about 46 GB of data and 4 GB of log, so edit sizes first.
2. Create and upgrade the database with the database package (PR 1): `Deploy-Database.ps1 -Environment Production`. Logins and roles with `Create-DatabaseUsers.sql` (gMSA logins; the agent-site login must never share roles).
3. `sql\Configure-SqlServer.sql`: max server memory, backup compression, FULL recovery, CHECKSUM page verify, TRUSTWORTHY off, Query Store. These are starting values to review with your DBA, not measured tuning.
4. A real SQL Server certificate, so `Encrypt=True;TrustServerCertificate=False` works.

## 8. Backup strategy

| Backup | Schedule | Gives |
|---|---|---|
| Full | daily 01:30 | Base of the chain |
| Differential | every 6 hours | Shorter restore |
| Transaction log | every 15 minutes | Data loss window (RPO) of about 15 minutes, if the chain is intact |
| Retention | `RetentionDays` (set by you, the jobs delete older files) | Keep a copy off the SQL server too |

`sql\Create-BackupJobs.sql` creates the four SQL Agent jobs (checksummed, compressed, `RESTORE VERIFYONLY`, primary-replica guard). Also back up, separately from the database: the **audit key file** and the **signing certificate** (remote operations, `docs/operations/PHASE-17-DISASTER-RECOVERY-GUIDE.md`), the evidence directory, and your site configuration and certificates (without private keys in source control).

**A backup is proven only by a restore.** `Test-Restore.ps1` restores the newest full backup to a scratch database, runs `DBCC CHECKDB` and `aud.usp_VerifyAuditChain`, and drops it. Run it before go-live and monthly. After a real restore also run the "ATM360 - Verify audit chain" job (Phase 15, section 11).

Proposed targets (yours to confirm, **not measured**): RPO 15 minutes, RTO 4 hours for the database, minutes for the application tier.

## 9. Failover strategy

| Layer | Strategy | What happens on failure |
|---|---|---|
| User site | N+1 nodes behind the balancer; any node can serve | Balancer drops the node (probe). Dashboard clients reconnect. The alert engine leader is held by a SQL application lock: when its node dies the lock is released and another node takes over, with nothing lost |
| Agent site | N+1 nodes behind the balancer | ATMs retry and keep a local journal (7 days or 1 GB by default), so a short outage loses nothing |
| SQL Server | Always On availability group with a listener; synchronous replica in the same site, asynchronous at the DR site | Connection strings use `MultiSubnetFailover=True;ConnectRetryCount=3;ConnectRetryInterval=10` (the generated configuration adds them when the parameters file sets `MultiSubnetFailover`). **The code has no application-level SQL retry** that I found, so requests in flight during the failover window fail and ATMs and dashboards retry. Measure that window on UAT |
| Redis | Primary and replica with Sentinel, or a managed service | Cross-node push is lost until it returns (see section 6) |
| Site | Warm standby in a second data centre: restored or replicated database, same package, certificates and DNS plan | Procedure to be rehearsed; not designed in detail here |

SQL Agent jobs (`09_Agent_Jobs.sql`, backup jobs) must exist on **every** replica and act only on the primary. The backup jobs guard themselves; check the `09` jobs for your topology. Failover test: fail over the listener on UAT while the simulator sends a load (`deploy/dev` and Phase 15C), and record errors, duration and recovery.

## 10. Certificates

| Certificate | Where | Notes |
|---|---|---|
| User site TLS | `LocalMachine\My`, bound to the HTTPS binding | From your enterprise CA; dashboard users must trust it |
| Agent site TLS | `LocalMachine\My` | From a CA **the ATMs trust** |
| CA chain for ATM client certificates | `LocalMachine\Root` and `CA` on the agent-site nodes | The site validates the chain; keep the CRL reachable from the web servers (`AgentRevocationMode=Online`) |
| ATM client certificates | On each ATM (PR 3) | `CN=TerminalId`, client authentication; lifetime 1 to 2 years, renewal tracker started 60 days ahead (Fleet certificate register) |
| Load balancer probe client certificate | On the balancer only | Optional, see section 5 |
| SQL Server certificate | On each replica | Trusted by the web servers |

`Verify-Atm360Server.ps1` warns 30 days before a site certificate expires. The package never contains a private key.

## 11. Production hardening (what the verifier checks)

| Control | Check |
|---|---|
| No password anywhere in site configuration; Windows integrated authentication | `SQL-002` |
| Encrypted SQL connection with a real certificate | `SQL-003` |
| OpenAPI off; no development signing key | `API-001`, `API-002` |
| OIDC over HTTPS, metadata over HTTPS | `USR-002`, `USR-003` |
| Agent site: ingest only, no worker string, engines off | `AGT-001`, `AGT-002`, `AGT-*` |
| Separate worker connection string on the user site | `USR-004` |
| Revocation checking on (warn in Lab/UAT, **fail in Production** if `NoCheck`) | `AGT-REV` |
| Backplane when more than one node | `USR-BP` |
| Pool: No Managed Code, dedicated gMSA, distinct per site, AlwaysRunning | `*-IIS-001` to `-003`, `IIS-007` |
| HTTPS only; agent site requires client certificate; user site does not | `*-IIS-005`, `-006` |
| Certificates present and not expiring within 30 days | `*-CERT-001` |
| TLS 1.0 and 1.1 disabled (warn) | `TLS-*` |
| Health probes answer | `*-HEALTH-*` |

Beyond these, Phase 15 section 12 and the Phase 17 security hardening guide remain the baseline: network zones, log folders not world-readable (the installer restricts them to the pool identity), no cardholder data (design rule of Phases 3 to 8, to be re-confirmed with your assessor), remote operations only after their own checklist. The verifier does not test network segmentation, firewall rules or Windows patch level.

## 12. Environments

`environments\lab`, `uat` and `production` `.parameters.json` hold only non-secret placeholders: lab (one server, no backplane), UAT and production (two user-site nodes, Redis, listener settings). The installer refuses a parameters file for another environment and refuses placeholder authority names.

## 13. Verified and not verified

**Verified** (PowerShell 7.4, Linux): `deploy/server/tests/Test-ServerPackage.ps1`, 11 tests. Configurations generated for lab, UAT and production pass every rule on both sites; they contain no secret; each of 14 production violations is rejected (and `NoCheck` only warns in Lab); the installer validates before any change and refuses shared, built-in or placeholder values; install, rollback, publish and restore dry-run plans; `Verify -ConfigOnly` returns exit 0 on good files and 1 on a broken one; the load balancer example is pass-through; the Redis example starts in a real `redis-server` (TLS and include lines removed for the test); SQL scripts pass static checks. All scripts parse. Earlier packages' tests still pass.

**Not verified:**
- Anything on Windows Server or IIS: the install steps (WebAdministration cmdlets, app pool settings with a gMSA, SSL flags, binding, per-pool environment variable), the IIS checks in Verify, and the Hosting Bundle check. The first run may need small fixes.
- `dotnet publish` of the Api (no SDK here).
- The two SQL scripts and `Test-Restore.ps1` against SQL Server (including `xp_dirtree`, `xp_delete_file`, `RESTORE FILELISTONLY` columns and Agent job creation), availability group behaviour, and the failover window.
- HAProxy (not installed here, so `haproxy -c` was not run), any other load balancer, Redis TLS and Sentinel, certificate issuance, TLS registry hardening.
- Real ATMs through the agent site, sizing and performance. No installer was built; a server MSI is not part of this PR (see the installers document).
