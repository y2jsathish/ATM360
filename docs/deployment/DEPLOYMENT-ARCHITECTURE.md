# Phase 19: Deployment architecture

Status: **PR 1 to 5 of 5 delivered.** Companion documents: `DEV-PACKAGE.md`, `ATM-PACKAGE.md`, `SERVER-PACKAGE.md`, `DEVOPS-PIPELINE.md`, `INSTALLERS.md`, `RUNBOOK.md`, `GO-LIVE-CHECKLIST.md`. This file is the anchor for the other Phase 19 documents. It defines the three packages, how the product's components map onto them, the four environments, versioning, artifact layout and the database package. PR 1 also ships the database package (`deploy/database/`). The rest is delivered in the order in section 9.

Phase 19 extends what exists: `docs/architecture/PHASE-15-DEPLOYMENT-GUIDE.md`, `deploy/` (windows, server, sql, live, remote-operations, fleet), `db/`, `vendor-lab/`, `tools/XfsExplorer` and the Agent publish steps. It redesigns no module and changes no application code.

## 1. What was and was not verified

| Verified here (Linux, PowerShell 7.4, no .NET SDK) | Not verified |
|---|---|
| Database package: script order, create and upgrade flows in `-DryRun`, environment guards, package contents and hashes (`deploy/database/tests/Test-DatabasePackage.ps1`, 8 tests pass) | Any run against SQL Server 2022 or `sqlcmd` |
| | Windows, IIS, Windows services, MSI tooling (WiX), code signing |
| | .NET build or tests in this environment (the SDK is not installed here) |
| | Real ATMs, vendor XFS providers, a private CA, a load balancer, Redis |

Installers are **not built** in PR 1. Later PRs add WiX sources and build scripts; they will say again, at that point, that no MSI was built or installed unless a Windows runner did it.

## 2. Component map: the request versus the repository

The request lists names that are not separate deployables in this repository. Packaging follows the code, not the list.

| Requested name | What it is in the repository | Packaged as |
|---|---|---|
| ATM360.Api | `src/Server/ATM360.Api` (ASP.NET Core, one binary) | Server: two IIS sites from one publish (user site, agent site) |
| ATM360.StatusProjection | `src/Status/ATM360.StatusProjection`, a library the Api hosts when `StatusProjection:Enabled` | Inside the Api user site |
| ATM360.SignalR | `DashboardHub` inside the Api; backplane is configuration (`deploy/live`) | Inside the Api; Redis or Azure SignalR is infrastructure |
| ATM360.Alerting | `src/Alerting/*`, hosted by the Api, leader-elected by a SQL application lock | Inside the Api user site |
| ATM360.RemoteOperations | `src/RemoteOperations/*`; server side in the Api (`CommandGateway`, off by default), agent side in `ATM360.RemoteOperations.Agent` | Server: inside the Api. ATM: inside the Agent. Both off until enabled |
| ATM360.FleetManagement | `src/Fleet/*`, hosted by the Api, `FleetManagement:Enabled` | Inside the Api user site |
| ATM360.Reporting | `ATM360.FleetReporting`, hosted by the Api | Inside the Api user site |
| ATM360.WebDashboard | **Does not exist.** The dashboard is WPF (`src/Dashboard/ATM360.Dashboard`, `net10.0-windows`). The XFS Simulator has a small web page (`wwwroot`) | Developer package: WPF dashboard and the simulator page. A web dashboard is a product decision, not a packaging task |
| ATM360.VendorCertification | `src/Certification/ATM360.VendorCertification`, a command line (`validate`, `report`, ...) | Developer and lab packages |
| ATM360.VendorCertificationRunner | **Does not exist** as a project. Lab certification today is the Explorer's certification checklist plus the `ATM360.VendorCertification` CLI over `vendor-lab/` | Lab package: the CLI and `vendor-lab/` templates under the name "VendorCertification". No new runner is invented |
| ATM360.XfsExplorer | `tools/XfsExplorer` (WPF, x86) | Developer (build from source) and lab (published x86, self-contained) |
| ATM360.XfsSimulator | `src/Simulator/ATM360.XfsSimulator` (ASP.NET Core) | Developer only |
| ATM360.Agent | `src/Host/ATM360.Agent` (x86 Windows service) | Lab and production ATMs |

**Consequence for the server package.** Phase 15 chose "one API binary, two IIS sites". The "seven components" of the production package are one publish with feature switches. A separate Windows service per component would be a redesign and is not proposed. The Api does not call `AddWindowsService`, so a Windows service host for the server needs a small code change; PR 4 treats this as an open decision and recommends IIS only (see section 9).

## 3. The three packages

```mermaid
flowchart LR
  subgraph DEV["Developer workstation (zip + PowerShell)"]
    D1["Api, StatusProjection, SignalR hub (one process)"]
    D2["XfsSimulator, XfsExplorer, VendorCertification CLI"]
    D3["WPF Dashboard"]
    D4[("SQL Server LocalDB or Docker, sample data")]
  end
  subgraph LAB["ATM lab machine (MSI, read-only)"]
    L1["Agent (x86 service)"]
    L2["XfsExplorer (x86, read-only)"]
    L3["VendorCertification CLI + vendor-lab templates"]
  end
  subgraph SRV["Production server (IIS + SQL + Redis)"]
    S1["Agent site: ingest only, client certificate"]
    S2["User site: Api, SignalR, alerting, health, status projection, remote operations, fleet, reporting"]
    S3[("SQL Server 2022 + Agent jobs")]
    S4[("Redis backplane")]
  end
  L1 -- "mTLS" --> S1
  S1 --> S3
  S2 --> S3
  S2 --- S4
```

| | Developer workstation | ATM lab machine | Production server |
|---|---|---|---|
| Purpose | Build, debug, simulate | Real-ATM validation | Central monitoring |
| Form | ZIP + `Setup-DevWorkstation.ps1` | MSI (WiX) + PowerShell wrapper | Server MSI or script bundle + IIS and SQL scripts |
| Platform | Windows 10/11 or Linux (partial) | Windows (the ATM's own OS), **32-bit process** | Windows Server 2022, SQL Server 2022 |
| Identity | Development certificates, local SQL | Client certificate per terminal | gMSA app pools, private CA |
| Safety | Fictional data only | **Read-only, no financial functions** | Least-privilege database roles |
| Delivered in | PR 2 | PR 3 | PR 4 |

### Non-negotiable restrictions (apply to every package)

1. **Read-only toward ATM hardware.** The Explorer's `ReadOnlyNativeApi` and the Agent allow-list stay as they are. No package adds a command that moves cash, cards or money. The lab package contains no dispense, deposit, transfer or settlement capability, and the installer must not enable Remote Operations on a lab machine (its default is off; the installer will not turn it on).
2. **No secrets in packages.** Connection strings carry no credentials (Windows integrated authentication); example files carry placeholders; a unit test already enforces this for the server examples. Private keys never travel in a package. The lab MSI installs the CA chain, not a terminal key.
3. **Signed or hashed.** Every artifact ships with SHA-256 sums. Signing is the customer pipeline's job; nothing here pretends to sign.
4. **Nothing changes the schema at start-up.** A DBA-approved identity runs the database package.

## 4. Environments

| | DEV | LAB | UAT | PRODUCTION |
|---|---|---|---|---|
| Who | One developer | Vendor lab, real test ATMs | Operations and QA, production-like | Operations |
| Configuration | `appsettings.Development.json`, debug logging, `ATM360_ENVIRONMENT=Development` | `appsettings.Lab.json`; Agent `appsettings.json` from the lab template | `appsettings.Production.json` from the examples, UAT values | Same file shape as UAT, production values, change-controlled |
| Certificates | ASP.NET Core dev certificate + a local test CA created by script; never trusted outside the machine | Lab CA (or the bank's test CA); one certificate per test terminal, CN = TerminalId | Bank issuing CA test hierarchy, real revocation checking (`AgentRevocationMode=Online`) | Production CA, online revocation, certificate renewal tracked in Fleet |
| Secrets | `dotnet user-secrets` or none (integrated auth) | None on disk; certificate from the machine store | Machine-level environment variables or the bank's vault; never in files | Vault or machine-level variables, rotation owner named |
| Database | LocalDB or SQL in Docker, **sample data allowed** (`10_Sample_Data_DEV_ONLY.sql`) | Shared lab SQL; **no sample data**, real test ATMs registered | UAT SQL, copy of production shape, **no sample data**, backup before every upgrade | SQL Server 2022 Enterprise/Standard, AG or FCI, full backup strategy |
| Logging | Console + file, Debug | File + Event Log, Information | File + Event Log + central collector, Information | Same as UAT; Warning for noisy sources; retention per policy |
| Monitoring | None required | Agent heartbeat file, Explorer export | `/health/live`, `/health/ready`, Verify-Deployment daily, alert test | Health probes on the load balancer, SQL Agent job alerts, certificate expiry report, on-call |
| Scaling | One process | One agent per ATM, one lab server | Two user-site nodes, Redis backplane (proves scale-out) | Two or more user-site nodes behind a TCP pass-through load balancer, Redis or Azure SignalR, sized per Phase 15 section 3 |

Promotion is one direction: the same signed artifact moves DEV, LAB, UAT, PRODUCTION; only configuration and secrets differ. Configuration is a separate artifact (section 6), so promoting does not rebuild.

The database scripts enforce the environment rules that can be enforced in code: sample data is Dev-only, and an upgrade needs a backup in UAT and Production.

## 5. Versioning

- **SemVer 2.0**, one product version for all artifacts of a release, stored in `deploy/VERSION` (currently `0.0.0-dev`). Pre-release tags: `-rc.N` for release candidates, `-ci.<run>` for pipeline builds, never promoted.
- **Assembly and file versions** come from the same number through MSBuild properties passed by the pipeline (`-p:Version=...`). PR 5 wires this; this PR changes no project file.
- **MSI versions** are `major.minor.build` only (the Windows Installer ignores the fourth field), so the pipeline maps `1.4.2-rc.1` to build number `1.4.2` plus a distinct `ProductCode` per version, with a fixed `UpgradeCode` for in-place upgrade.
- **Database schema** has no version table today (the platform never changes its own schema). The package version is recorded in the deployment journal and in `VERSION` inside the package. Whether to add a `SchemaVersion` row is a recommendation for PR 5 (decision for the owner, section 9).
- **Compatibility rule:** the database is upgraded first and only by additive scripts, so the previous application version keeps working against the new schema. This is what makes an application rollback cheap (reinstall the previous version) and a database rollback expensive (restore).

## 6. Artifact structure

```
artifacts/<version>/
  database/ATM360-database-<version>.zip         deploy/database (built in PR 1)
  server/ATM360-server-<version>.zip|.msi        Api publish (win-x64), IIS scripts, SQL, examples; MSI = file layout only (PR 4, 5)
  agent/ATM360-agent-<version>-win-x86.msi       Agent, self-contained, win-x86                          (PR 3)
  lab/ATM360-lab-<version>-win-x86.msi           Agent + XfsExplorer + VendorCertification + templates   (PR 3)
  dev/ATM360-dev-<version>.zip                   scripts, profiles, compose files, sample data           (PR 2)
  config/<environment>/                          appsettings and parameter files, no secrets             (PR 5)
  offline/ATM360-offline-<version>.zip           all of the above + NuGet and runtime caches             (PR 5)
  upgrade/ and rollback/                         previous-version manifest, rollback scripts             (PR 5)
  SHA256SUMS.txt  RELEASE-NOTES.md  sbom.json
```

## 7. Database

The database package is `deploy/database/` (details in its README). It **wraps** the existing scripts, which stay the source of truth.

| Need | How it is met |
|---|---|
| Create scripts | `db/00` to `09` (first install), run by `Deploy-Database.ps1 -Mode Create` |
| Upgrade scripts | `db/11` to `29`, all written re-runnable; `-Mode Upgrade` runs only these |
| Rollback scripts | **There are no "down" scripts, by design:** upgrades only add objects. Rollback is restore of the copy-only backup that `Upgrade` takes first (`Rollback-Database.ps1`). Anything written after the backup is lost, so rollback is a decision for the change owner, and the application is rolled back first if it can be |
| Seed scripts | `08` production seed (always, in Create). `10` sample data: Dev only |
| Validation scripts | `99_Validate.sql` and `Verify-Deployment.sql`, run by `Validate-Database.ps1` and automatically after Create and Upgrade |
| Package | `Build-DatabasePackage.ps1`: versioned folder + zip + SHA-256 sums; fails if `db/` and the manifest disagree |

Known limitation: `00_Create_Database.sql` pre-allocates about 46 GB of data and 4 GB of log with fixed file names. `Deploy-Database.ps1 -DevSmallFiles` (Dev only) runs a generated copy with 64 MB files, so the production script is not edited. Dev also has `-SkipAgentJobs` (LocalDB has no SQL Agent), `-SkipVerify` and `-TrustServerCertificate` (Dev and Lab); all are refused in UAT and Production.

## 8. Security posture carried into packaging

The server layout keeps Phase 15's two sites and three database logins (`atm360_ingest`, `atm360_api`, `atm360_worker`), TLS terminated on the site (the load balancer must be TCP pass-through, or client-certificate forwarding must be built, which it is not), and certificate revocation on by default. Phase 15 section 12 stays the hardening baseline; PR 4 turns it into a script plus a verification script.

## 9. Delivery plan and open decisions

| PR | Content | Needs your decision |
|---|---|---|
| **1 (this)** | `DEPLOYMENT-ARCHITECTURE.md`, database package, `deploy/VERSION` | Approve the component map in section 2 (especially: no web dashboard, no separate Runner project) |
| 2 (delivered) | `DEV-PACKAGE.md`, developer ZIP, `Setup-DevWorkstation.ps1`, Visual Studio launch profiles, local config, docker-compose for SQL, dev certificates and tokens, sample data, small-file dev database | Docker SQL image is Microsoft's SQL Server 2022 Linux image; LocalDB works only with `-SkipAgentJobs` |
| 3 (delivered) | `ATM-PACKAGE.md`, WiX source for the lab MSI, build script, silent install, upgrade, rollback, health verification, lab restriction checks | WiX v4/v5 and a Windows build runner; code-signing certificate owner. A separate production-ATM agent MSI is not built: the lab MSI contains the same Agent; decide in PR 5 whether a lean Agent-only MSI is wanted |
| 4 (delivered) | `SERVER-PACKAGE.md`, IIS install, release folders and rollback, load balancer and Redis examples, SQL setup, backup jobs and restore test, failover strategy, hardening and its verifier | Windows service host: IIS only was implemented; adding `AddWindowsService` to the Api remains a code-change option (see SERVER-PACKAGE.md section 4) |
| 5 (delivered) | `DEVOPS-PIPELINE.md`, Azure DevOps and GitHub Actions, version script, release layout, `INSTALLERS.md` (server MSI, offline, upgrade, rollback packages), `RUNBOOK.md`, `GO-LIVE-CHECKLIST.md` | Signing; whether to add a `SchemaVersion` record; artifact store; a lean Agent-only MSI for production ATMs; Windows service host for the Api |

Each PR will list what was not verified. None will claim an installer was built, signed or installed unless a Windows machine actually did it.
