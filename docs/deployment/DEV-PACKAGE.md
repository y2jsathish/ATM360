# Developer workstation package

Phase 19, PR 2. Purpose: build, debug and demonstrate ATM360 on one machine with no real ATM and no real identity provider. **Development only.** Nothing here is for a lab or production machine.

## 1. What you get

| Item | Where | Notes |
|---|---|---|
| Setup script | `deploy/dev/Setup-DevWorkstation.ps1` | Checks tools, makes certificates, starts SQL Server in Docker, creates the database with sample data, writes local API config. `-DryRun` shows the plan |
| Start script | `deploy/dev/Start-DevStack.ps1` | Runs the API and the XFS simulator; Ctrl+C stops both |
| Certificates | `deploy/dev/New-DevCertificates.ps1` | Local test CA, `localhost` server certificate, one client certificate per simulated terminal (`CN=<TerminalId>`) |
| Dev tokens | `deploy/dev/New-DevToken.ps1` | HS256 bearer token for the API's `Api:Auth:DevelopmentSigningKey` mode |
| Docker | `deploy/dev/docker-compose.dev.yml` | SQL Server 2022 Developer (with SQL Agent), optional Redis for the SignalR backplane. Ports bind to 127.0.0.1 |
| Local config | `deploy/dev/appsettings.Development.template.json` | Rendered to `src/Server/ATM360.Api/appsettings.Development.json` (git-ignored) |
| Visual Studio | `ATM360.slnLaunch`, `Properties/launchSettings.json` in the API and simulator | Multi-project start profile and per-project debug profiles |
| Sample data | `db/10_Sample_Data_DEV_ONLY.sql`, `deploy/dev/Add-DevFleet.ps1` | Ten fictional ATMs, plus a simulator fleet of any size |
| Developer ZIP | `deploy/dev/Build-DevPackage.ps1` | Scripts, compose file, templates, `db/`, guide. No source, binaries, certificates or passwords |

### Component map (what runs where)

| Requested component | In the dev stack |
|---|---|
| ATM360.Api, StatusProjection, SignalR hub, Alerting | **One process**: `ATM360.Api` with `Alerting`, `HealthScoring`, `StatusProjection` enabled and `DashboardHub` on. Redis backplane optional (`-WithRedis`) |
| ATM360.XfsSimulator | Separate process, `http://localhost:5080` (browser dashboard at `/`) |
| ATM360.XfsExplorer | Build and run from `tools/XfsExplorer` (WPF, Windows). Against the simulator it has nothing to read; it needs a real or registry-backed XFS manager |
| ATM360.VendorCertification | `dotnet run --project src/Certification/ATM360.VendorCertification -- validate --root vendor-lab` |
| ATM360.WebDashboard | Does not exist. Use the simulator page, the OpenAPI page and the WPF dashboard |

## 2. Prerequisites

Windows 10/11 with PowerShell 5.1 or 7, **.NET 10 SDK**, Docker Desktop (for `-SqlMode Docker`), and `sqlcmd`. Visual Studio 2022 17.11 or later for the multi-project profile. The setup script reports what is missing; it installs nothing.

## 3. First run

```powershell
cd deploy\dev
.\Setup-DevWorkstation.ps1 -DryRun       # read the plan
.\Setup-DevWorkstation.ps1 -TrustCa      # certificates, SQL in Docker, database, config
.\Start-DevStack.ps1
```

`-TrustCa` imports the dev CA into your **CurrentUser** trusted roots (Windows shows a prompt). The API validates terminal certificates against the machine chain, so without it the simulator's mutual-TLS calls are rejected. Remove it later with `.\New-DevCertificates.ps1 -Untrust`.

Call the API with a dev token:

```powershell
$key = Get-Content .\.local\signing-key.txt
$t = .\New-DevToken.ps1 -SigningKey $key -Roles Administrator
curl.exe -k -H "Authorization: Bearer $t" https://localhost:5001/api/v1/atms
```

Then open `http://localhost:5080/`, generate a fleet, run a scenario, and watch the ATMs change state through ingest, projection and alerting. `.\Add-DevFleet.ps1 -Count 100` registers the same fleet in the database first.

## 4. How it differs from production, on purpose

| Topic | Dev | Production |
|---|---|---|
| Database login | SQL login `sa` in a throw-away container; password in git-ignored files | Windows integrated, three least-privilege roles |
| Role separation | **Not exercised** (one login holds everything). Do not trust dev runs for role-separation behaviour | `atm360_ingest`, `atm360_api`, `atm360_worker` |
| User sign-in | Development signing key (the API refuses it outside the Development environment) | OIDC |
| Agent site | Same process as the user site | Separate IIS site, mutual TLS required |
| Revocation | `AgentRevocationMode=NoCheck` (dev certificates have no CRL) | `Online` |
| Database files | 64 MB (`-DevSmallFiles`) | About 46 GB data, 4 GB log |
| Sample data | Allowed | Refused by the scripts |
| TLS to SQL | `TrustServerCertificate` | Trusted certificate |

The one file that holds a password is the git-ignored `appsettings.Development.json` (and `.local\sa-password.txt`). They are for a local container only. `.gitignore` covers `deploy/dev/.local/`, that file and `*.pfx`; do not remove those lines.

## 5. Limits you should know about

- **The WPF dashboard cannot use a dev token.** Its sign-in mode is Msal. To use it you need a real OIDC provider (Entra ID or Keycloak) and the settings in `src/Dashboard/ATM360.Dashboard/appsettings.json`. This package does not set one up.
- **The simulator is not an XFS provider.** It stands in for what an agent sends. It cannot prove vendor behaviour (Phase 15C, section 2).
- **LocalDB:** `-SqlMode Existing -SqlServer '(localdb)\MSSQLLocalDB'` skips `09_Agent_Jobs.sql` because LocalDB has no SQL Agent, so partition maintenance does not run. Prefer Docker.
- **Linux/macOS:** the certificate, token and package scripts run on PowerShell 7; the WPF projects and Visual Studio profile do not.
- The dev ZIP is a ZIP, not an MSI, on purpose: a developer installer adds nothing over `git clone` plus the setup script.

## 6. Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `docker compose ... ATM360_DEV_SA_PASSWORD` error | Run through `Setup-DevWorkstation.ps1`, or set the variable from `.local\sa-password.txt` |
| `00_Create_Database.sql` says the database exists | Remove the container volume (`docker compose -f deploy/dev/docker-compose.dev.yml down -v`) or pick another `-DatabaseName`; file names are fixed, so two ATM360 databases in one server collide |
| Simulator calls get 401 or 403 | CA not trusted (`-TrustCa`), certificate expired (90 days), or the terminal is not registered (`Add-DevFleet.ps1`) |
| API fails at start with `DevelopmentSigningKey` | The environment is not `Development`; use `Start-DevStack.ps1` or the VS profile |
| `sqlcmd` TLS error | Add `-C` (the scripts pass it for Dev) or install a recent sqlcmd |

## 7. Not verified

Verified here (Linux, PowerShell 7.4, no .NET SDK, no SQL Server): `deploy/dev/tests/Test-DevPackage.ps1` proves that the certificates form a valid chain with the right subject and client-auth usage, that the token signature verifies, that the config template renders valid JSON, that the setup and start scripts' dry runs list the right steps, that the compose file parses, and that the ZIP builds with no secrets in it. `deploy/database/tests` still passes with the new Dev options.

**Not verified:** a real run of Setup (Docker, sqlcmd, SQL Server), `dotnet run` of the API or simulator (no SDK here), that Kestrel accepts the client certificates as configured, that the API's chain validation trusts the dev CA on Windows, the Visual Studio `.slnLaunch` format on your Visual Studio version, Windows PowerShell 5.1 behaviour of the certificate script, and the WPF dashboard. Treat the first run as a test of this package and report what breaks.
