# ATM360 Web portal: DEV installation

Package: `ATM360-Web-DEV.zip`, version in `VERSION`. Target: the same Windows Server that runs the ATM360 DEV server (DESKTOP-8FPJU0L), or any Windows Server that can reach the UserSite.

**Status of these instructions:** the scripts were written and parsed but have **not been executed on Windows**. Treat the first run as a test on a throw-away VM, and always run `-DryRun` first.

## Quick start (no install)

To just try the portal: unzip, make sure the ASP.NET Core 10 runtime is installed, then double-click `Run-ATM360Web.cmd` (or run `Run-ATM360Web.ps1 -CaFile <dev-ca.crt>`). It asks for a DEV token (or reads `$env:ATM360_TOKEN` / `-TokenFile`), uses the server certificate already in the machine store, and serves `https://<host>:5003/` in that console until Ctrl+C. It installs nothing and changes no service, certificate, firewall or registry setting. Not executed on Windows by its author; read the script first.

## Host in IIS instead of a Windows service

`scripts\Install-ATM360WebIIS.ps1` creates its own application pool and site `ATM360-Web` (HTTPS on port 5003, in-process). Prerequisites: IIS with the WebSocket Protocol feature, the .NET 10 Hosting Bundle, a server certificate for the host name. It does not change other sites, the existing ATM360 services, the database or any certificate. Run `-DryRun` first.

```powershell
.\Install-ATM360WebIIS.ps1 -HostName desktop-8fpju0l -ApiBaseUrl https://desktop-8fpju0l:5002/ -CaFile C:\ATM360\certs\dev-ca.crt -DevTokenFile C:\ATM360\certs\dev-token.txt -DryRun
```
Then without `-DryRun`. Undo: `-Rollback` (previous release) or `-Remove` (site and pool; files kept). Use either the IIS script or the Windows-service installer, not both on the same port. Written but not executed on Windows.

## What gets installed

| Item | Value |
|---|---|
| Service | `ATM360-Web`, runs as `NT SERVICE\ATM360-Web`, delayed automatic start |
| Endpoint | `https://<host>:5003` (Kestrel, TLS only). 5003 is a proposal: the installer refuses 5001 and 5002 and refuses a port that is already listening |
| Files | `C:\ATM360\web\releases\<version>-<utc>\`, junction `C:\ATM360\web\current`, logs `C:\ATM360\logs\web`, state `C:\ATM360\web\install-state.json` |
| Needs | ASP.NET Core 10 runtime; a server certificate for the host name already in `LocalMachine\My` (the DEV server certificate is fine); the UserSite reachable at the `ApiBaseUrl` |
| Does not touch | `ATM360-AgentSite`, `ATM360-UserSite`, ports 5001/5002, the ATM360 database or SQL Server, existing certificates (it only reads the store and grants the service read access to **one** private key), any ATM |

The portal has no database connection. If the API cannot reach SQL Server the portal shows the API's "not ready" state.

## 1. Prepare

1. Copy and edit `configuration\web-dev.parameters.example.json` to `web-dev.parameters.json`. Fill host name, `ApiBaseUrl` (the UserSite, for example `https://desktop-8fpju0l:5002/`), `ApiTrustedCaFile` (the DEV CA certificate, `dev-ca.crt`, so the portal trusts the UserSite certificate without disabling validation; leave empty if the OS already trusts it), `ServerCertSubject`.
2. **DevToken mode (lab only):** mint a DEV bearer token for the DEV signing key as you do for the WPF dashboard (`ATM360_TOKEN`), with `roles` and scope claims (`atm360_scope_all` = `true` for the whole fleet), and save it to a file only administrators can read, for example `C:\ATM360\certs\dev-token.txt`. DEV tokens expire; to refresh, run the installer again with a new file.
3. **Entra mode:** register the app (see `docs\web\01-ARCHITECTURE-ASSESSMENT.md`, section 4), set `AuthMode` to `Entra`, fill `EntraAuthority`, `EntraClientId`, `EntraApiScope`, and set the client secret as the **machine** environment variable `ATM360_WEB_ENTRA_SECRET`. `AuthMode` is explicit: a failing Entra sign-in never falls back to DEV.
4. Make sure the firewall allows the web port from the operator network (`-OpenFirewall` adds one inbound rule named "ATM360 Web").

## 2. Dry run, then install (elevated PowerShell)

```powershell
cd <unzipped>\scripts
.\Install-ATM360Web.ps1 -ParametersFile ..\configuration\web-dev.parameters.json -DevTokenFile C:\ATM360\certs\dev-token.txt -DryRun
.\Install-ATM360Web.ps1 -ParametersFile ..\configuration\web-dev.parameters.json -DevTokenFile C:\ATM360\certs\dev-token.txt -OpenFirewall
```

## 3. Verify

```powershell
.\Verify-ATM360Web.ps1 -ParametersFile ..\configuration\web-dev.parameters.json -ApiToken $env:ATM360_TOKEN
```

It checks the service, the HTTPS certificate against the host name, the anonymous redirect, security headers, that plain HTTP does not serve data, the API's `/health/ready`, optionally a real `GET /api/v1/fleet/summary` with your token, certificate expiry, and that rendered configuration holds no secret. It changes nothing and exits non-zero on any FAIL.

Then sign in with a browser at `https://<host>:5003/` and confirm: Overview numbers match the WPF dashboard; the live indicator says **Live**; DN200V-LAB01 shows five devices; Cash shows **Not available** for CIM.

## 4. Roll back

```powershell
.\Rollback-ATM360Web.ps1 -DryRun
.\Rollback-ATM360Web.ps1          # previous release
.\Rollback-ATM360Web.ps1 -Remove  # uninstall the web service (releases and logs are kept)
```

Rolling back or removing the portal does not affect the ATM360 server, database or the WPF dashboard.

## Troubleshooting

* Service starts then stops: `C:\ATM360\logs\web`, Windows Event Log. A startup error naming `Portal:` means the configuration guard refused to start (for example DevToken outside Development).
* "No API access token": the DEV token expired or `ATM360_TOKEN` is missing from the service environment. Re-run the installer with a fresh token file.
* Browser shows certificate warning: the certificate does not match the host name used in the URL.
* Live indicator "Live (polling)": the signed-in user's scope is narrower than the whole fleet (expected for region-scoped users); "Offline": the hub is unreachable, data stays on screen marked stale.


## Portal and API versions (read before installing 0.2.0-dev)

Portal 0.2.0-dev uses endpoints that exist only in the matching build of `ATM360.Api`: `GET /devices`, `GET /events`, `GET /ingest/quarantine`, `GET /fleet/trends`, `GET /analytics/fault-trend`, the `sort`/`dir` parameters of `GET /atms`, and the hub messages `HeartbeatSeen` and `HealthChanged`. Against the API that is running in the lab today:

- Overview, Fleet (unsorted by column), ATM detail, Alerts, Cash and the existing Analytics tables keep working.
- Devices, Events, Quarantine and the trends say plainly that the API is older than the portal; they do not show empty results.
- Live heartbeat and health updates start only after the API is updated.

**This package does not update or restart the API.** Updating `ATM360.Api` (services ATM360-AgentSite / ATM360-UserSite, ports 5001 and 5002) is a separate step that you decide and schedule; nothing in these scripts touches those services. After the API update the Quarantine page additionally needs `db/optional/Grant-QuarantineRead.sql`, which is a database permission change that needs your approval.

## Verify the IIS site (read-only)

```powershell
$env:ATM360_TOKEN = Get-Content C:\ATM360\certs\dev-token.txt -Raw   # lab only
.\scripts\Verify-ATM360WebIIS.ps1 -HostName desktop-8fpju0l -ApiBaseUrl https://desktop-8fpju0l:5002/ `
    -ApiToken $env:ATM360_TOKEN -Terminal DN200V-LAB01 -WatchHeartbeatSeconds 90
```
It checks the pool and site, HTTPS binding, certificate, WebSockets, Hosting Bundle, health and headers over HTTPS, the API, that ports 5001/5002 and the ATM360 services are still there (it only looks), that logs hold no token, and, with a token, the fleet summary, the live hub negotiation, the five devices and whether the heartbeat moved. It exits 1 on any FAIL. **It has been parse-checked on Linux but not yet run on Windows**; report its output if anything fails.

## Manual validation list for the DEV machine (not yet done)
1. Open the portal by host name; Overview shows DN200V-LAB01 and the live indicator reads Live.
2. Devices lists five DN200V devices; the CDM shows state Online and alarm Raised as separate columns.
3. Fleet: click the Health header; the order changes across all pages, not only the visible one.
4. Watch Last heartbeat on Fleet for two minutes; it advances without a page reload (needs the updated API).
5. API-unavailable and recovery behaviour is covered by automated stub tests (executed). To see it live, do **not** stop ATM360-AgentSite or ATM360-UserSite and do not block ports 5001 or 5002: that would also hit the agent and the WPF dashboard. Ask for a safe procedure first.
6. Quarantine (Supervisor token): after the permission grant, the 1,679 historical lab rows appear, read-only, with reason codes.
