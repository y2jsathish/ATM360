# ATM360 Server DEV package: install guide

Target: one Windows Server (2019 or later) with SQL Server 2022 (the database scripts were run on SQL Server 2022 RTM-CU28; compatibility level 160) and the **ASP.NET Core 10 runtime**. The .NET version is the repository's (`net10.0`); it was not changed.

**Status of the scripts.** The database scripts, the API, the end-to-end test and the certificate generator were executed (Linux container with SQL Server 2022; see `READINESS-REPORT.md`). `Install-ATM360Server.ps1`, `Verify-ATM360Server.ps1` and `Rollback-ATM360Server.ps1` have been parsed and dry-run on Linux only. **Their Windows-only steps (services, certificate store, ACLs, firewall) have never run on Windows Server.** Do a `-DryRun`, then a throw-away VM, before the lab machine.

## 0 Quick path: ATM360-Setup.exe
Unzip the package, right-click `ATM360-Setup.exe` in the package root and run it (it asks for administrator rights). It checks prerequisites (Windows PowerShell 5.1, PowerShell 7, `sqlcmd`, ASP.NET Core 10 runtime) and tells you what is missing before changing anything. It then asks for the server name, SQL Server and ports, creates the DEV certificates in `C:\ATM360\certs`, shows the install plan (dry run), asks for confirmation, runs `Install-ATM360Server.ps1`, then `Verify-ATM360Server.ps1`. It only drives the scripts in sections 2 to 5 below; it has no installer logic of its own. Options: `--dry-run` (plan only), `--yes` (accept defaults), `--host <name>`, `--sql <server>`. Its log is `C:\ATM360\logs\setup-<time>.log`. **It was built on Linux and has not been run on Windows**, so a failed first run is possible; the manual steps below are the fallback.

## 1 Before you start
* Unzip `ATM360-Server-DEV.zip` to a folder such as `C:\ATM360-pkg`. Check `SHA256SUMS.txt`.
* PowerShell 5.1 for the installer; PowerShell 7 (`pwsh`) for the certificate generator and the end-to-end test.
* `sqlcmd` on the server. A SQL Server you may create a database on (a DBA login runs `Deploy-Database.ps1`; the application never gets DDL rights).
* Pick a host name that clients will use, for example `atm360-dev.example.local`. It goes in the server certificate and `HostName` below.

## 2 Certificates (DEV CA, never for production)
```powershell
pwsh .\certificates-template\New-Atm360DevCertificates.ps1 -ServerName atm360-dev.example.local -TerminalId DN200V-LAB01 -OutputPath C:\ATM360\certs -WithRogue
```
Creates `dev-ca.crt`, `server.pfx`, `client-DN200V-LAB01.pfx`, `rogue-DN200V-LAB01.pfx` (must be refused) and `passwords.txt` in `C:\ATM360\certs`, **outside the package**. Delete `passwords.txt` and `dev-ca.pfx` when done. A DEV signing key for tokens: any random 32+ bytes in a file, e.g. `[Convert]::ToBase64String((1..48|%{Get-Random -Max 256})) | Set-Content C:\ATM360\certs\signing.key`.

## 3 Parameters
Copy `configuration\server-dev.parameters.example.json` to `server-dev.parameters.json` and edit: `SqlServer`, `HostName`, `ServerCertSubject`, ports, `LogRoot`. `AuthMode` is `DevToken` (tokens signed with the DEV key; the user site runs in the Development environment) or `Oidc` (set `Authority`). **No secret goes in this file.**

## 4 Install
```powershell
$env:ATM360_SERVER_PFX_PASSWORD = '<server.pfx line of passwords.txt>'
.\scripts\Install-ATM360Server.ps1 -ParametersFile .\configuration\server-dev.parameters.json -CertDirectory C:\ATM360\certs -TrustDevCa `
    -DevSigningKeyFile C:\ATM360\certs\signing.key -DeployDatabase -DataPath D:\SQLData\ -LogPath L:\SQLLogs\ `
    -RegisterDn200v -CsvDirectory \\<sqlhost>\atm360csv\ -OpenFirewall -DryRun        # remove -DryRun when the plan looks right
```
It creates the database (or upgrades it after a verified backup: add `-BackupFile`), grants the two service accounts `NT SERVICE\ATM360-AgentSite` and `NT SERVICE\ATM360-UserSite` their database roles, makes the projection engine the one status writer, registers `DN200V-LAB01` with its five devices, and starts the two services. Details of every step: the comment block at the top of the script.

## 5 Verify
```powershell
$env:ATM360_CLIENT_PFX_PASSWORD = '<client-DN200V-LAB01.pfx line of passwords.txt>'
.\scripts\Verify-ATM360Server.ps1 -ParametersFile .\configuration\server-dev.parameters.json -SqlServer <server> -ProbePfx C:\ATM360\certs\client-DN200V-LAB01.pfx -CaCert C:\ATM360\certs\dev-ca.crt
```
Exit code 0 means no FAIL. Then replay the DN200V (needs short status timers, see `E2E-TEST-CHECKLIST.md`): add `-RunEndToEnd -TokenFile <token>`.

## 6 Connect the real DN200V (later, on purpose)
Agent 0.3.0 has transport **disabled**. Do not enable it until `Verify` and the replay pass. Merge `configuration\Agent.Transport.dn200v.example.json` into the agent configuration, install `client-DN200V-LAB01.pfx` into `LocalMachine\My` on the ATM, restart the agent. Heartbeats, device statuses and hardware events then arrive. **Agent 0.3.0 does not publish CIM cash-unit snapshots** (Agent 0.4.0 work); the server side is ready (`CASH-CONTRACT.md`).

## 7 Operator dashboard
`dashboard\` holds the WPF dashboard (run it on an operator PC). Copy `appsettings.dev.example.json` to `appsettings.json`, set `ApiBaseUrl`, set the `ATM360_TOKEN` environment variable to a DEV token (`deploy\dev\New-DevToken.ps1` in the repository mints one for your signing key), start `ATM360.Dashboard.exe`. The WPF application has **not been run** in this project's cloud environment.
