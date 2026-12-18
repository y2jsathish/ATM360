# DN200V machine side: connect ATM360.Agent to the DEV server

Do this only after `Verify-ATM360Server.ps1` shows 0 FAIL and, ideally, after the replay
(`scripts\Invoke-ReplayOnThisServer.ps1`) passed. Server host name used below: `desktop-8fpju0l` (use the one in `C:\ATM360\server-dev.parameters.json`).

## Quick way: ATM360-AtmCheck.exe
Copy `atm-tools\ATM360-AtmCheck.exe` to the ATM together with `dev-ca.crt` and `client-DN200V-LAB01.pfx` (same folder), double-click it (it asks for administrator).
* `ATM360-AtmCheck.exe --setup` imports the two certificates, writes the Transport block (after asking), validates the agent config and offers to restart the service, then runs the checks.
* `ATM360-AtmCheck.exe` alone is read-only: service, config, certificate, CA trust, DNS, port 5001, server certificate, mutual-TLS acceptance and clock difference; each FAIL says what to fix.
* It sends no transaction or command. The manual steps below are what it automates.

## 0. What you need to carry from the server (DEV only)
| File (server `C:\ATM360\certs`) | Goes to the ATM? |
|---|---|
| `dev-ca.crt` (public CA certificate) | yes |
| `client-DN200V-LAB01.pfx` + its password (line `client-DN200V-LAB01.pfx=` in `passwords.txt`) | yes, for the import only |
| `dev-ca.pfx`, `server.pfx`, `rogue-*.pfx`, `signing.key`, `passwords.txt` | **never** |

Move the two files with a USB stick or an admin share. After the import, delete the copies from the ATM (the key then lives only in the certificate store).

## 1. Network and time (check first, in PowerShell on the ATM)
1. Name resolution: `Resolve-DnsName desktop-8fpju0l` or add a line to `C:\Windows\System32\drivers\etc\hosts`.
   The Agent URL must use this **name**, not an IP address; the server certificate is issued to that name.
2. Port: `Test-NetConnection desktop-8fpju0l -Port 5001` must say `TcpTestSucceeded : True`.
   If False: the server firewall rule "ATM360 Agent site" is missing or a network firewall blocks 5001. (Port 5002 is the dashboard and is not needed by the ATM.)
3. Clock: ATM and server must be within 5 minutes (`w32tm /query /status`), otherwise events are rejected as too far in the future.

## 2. Certificates (elevated PowerShell on the ATM)
```powershell
Import-Certificate -FilePath .\dev-ca.crt -CertStoreLocation Cert:\LocalMachine\Root
$pw = Read-Host -AsSecureString 'client PFX password'
$c  = Import-PfxCertificate -FilePath .\client-DN200V-LAB01.pfx -CertStoreLocation Cert:\LocalMachine\My -Password $pw
$c.Subject; $c.Thumbprint          # Subject must be CN=DN200V-LAB01; copy the 40-character thumbprint
```
The Agent runs as LocalSystem, which can use LocalMachine keys, so no extra key permission is needed.
`dev-ca.crt` is trusted only on this lab ATM; never import it on a production machine.

## 3. Agent configuration
Edit `C:\ProgramData\ATM360\appsettings.Local.json` (create it if missing; keep every setting already in it, add/merge the `Transport` block):
```json
{
  "Transport": {
    "Enabled": true,
    "ServerUrl": "https://desktop-8fpju0l:5001/",
    "TerminalId": "DN200V-LAB01",
    "CertificateThumbprint": "<40 hex characters from step 2>",
    "CertificateStoreLocation": "LocalMachine",
    "CertificateStoreName": "My",
    "HeartbeatInterval": "00:00:30",
    "BatchSize": 200
  }
}
```
Use the exact property names from `deploy\server-dev\configuration\Agent.Transport.dn200v.example.json` in the package if they differ from this sketch; that file is the reference.
* `TerminalId` must equal the certificate CN and the id registered on the server (`DN200V-LAB01`).
* The server registers each device by a name that **must equal the agent's `Monitoring:Devices:DeviceId` for that device**. An event whose device name the server does not know is refused as `UnknownDevice` and quarantined; the agent keeps running and heartbeats still work, so this fails silently (found on the first real run: the ATM used `DN200V-IDC`, `-CDM`, `-CIM`, `-PTR`, `-SIU` while the server had `DN200V-LAB01-...`). Read the real names from the ATM (`DeviceId` in the agent's journal or in `Monitoring:Devices` of its settings) and make `devices.dn200v.csv` match before registering, or rename in the database:
  `UPDATE core.ATMDevice SET LogicalName = CASE DeviceClass WHEN 1 THEN N'DN200V-IDC' WHEN 2 THEN N'DN200V-CDM' WHEN 8 THEN N'DN200V-CIM' WHEN 4 THEN N'DN200V-PTR' WHEN 6 THEN N'DN200V-SIU' END WHERE AtmId = 1 AND DeviceClass IN (1,2,4,6,8);`
  Check for refused events with `SELECT COUNT(*) FROM evt.QuarantinedEvents`.

Validate, then restart:
```powershell
& "${env:ProgramFiles(x86)}\ATM360\Agent\ATM360.Agent.exe" --validate-config     # default MSI path; must report no errors
Restart-Service ATM360Agent
Get-Service ATM360Agent
```

## 4. Check on the ATM
* Agent log (see `docs\deployment\DN-LAB-INSTALLATION-GUIDE.md` for the log folder, or Event Viewer > Application): no TLS, certificate or 401/403 messages; heartbeats sent every 30 s.
* If the log says the server certificate is untrusted: step 2 CA import was not done in `LocalMachine\Root`, or the URL host name does not match the certificate.
* If it says the client certificate was refused (403): the certificate CN is not `DN200V-LAB01` or it was not issued by the DEV CA.

## 5. Check on the server (about 30–60 s later)
```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File D:\Claude\ATM360\ATM360-Server-DEV\scripts\Verify-ATM360Server.ps1 -ParametersFile C:\ATM360\server-dev.parameters.json
```
and in SQL: `SELECT * FROM core.Heartbeat;` should show `LastSeenUtc` within the last minute, and the dashboard shows DN200V-LAB01 InService with five devices.
Then run the manual steps in `E2E-TEST-CHECKLIST.md` ("Real ATM"): stop the agent service, watch Silent then Disconnected, start it, watch recovery. **Do not run any cash or financial transaction for this test**; ATM360 sends no transaction or remote commands and the server never talks to XFS hardware.

## 5b. Lab only: the revocation check
The agent checks the server certificate for revocation (`Transport.RevocationCheck`, default `Online`). The DEV CA publishes no revocation list, so with the default the agent logs
`Sending failed (... RevocationStatusUnknown)` and delivers nothing. This was seen on the first real DN200V run. Agent builds before 0.3.1 have no such setting.
For this lab: update the agent files with `atm-tools\Update-Atm360AgentFiles.ps1 -SourcePath <folder with the 0.3.1 agent files> -SetRevocationNoCheck`
(backup first, automatic restore if the new agent does not start, settings and queued events untouched). `NoCheck` still validates the chain, the host name and the expiry.
**Production must keep `Online` and the CA must publish a CRL or OCSP.** `ATM360-AtmCheck.exe` now probes with the same revocation mode the agent is configured for.

## 6. What to expect and known limits
* Agent 0.3.0 does **not** publish CIM cash-unit snapshots. Cash data (units 5/8/9/10) is proven by the replay only; the real ATM will show device status and heartbeats, not cash levels.
* With the status timers at their normal values the ATM turns Silent/Disconnected after minutes, not seconds.

## 7. Rollback (ATM)
Set `"Enabled": false` in the `Transport` block, `Restart-Service ATM360Agent`. The agent returns to local-only (transport disabled) operation. Optional clean-up: remove the certificate from `LocalMachine\My` and `dev-ca.crt` from `LocalMachine\Root`.
