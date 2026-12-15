# ATM360 Agent: DN lab installation guide (MSI, EXE, ZIP)

> **Updated after the first real DN200V install:** paths are now made absolute, the configuration is checked by the Agent's own validator before anything is installed, `CashInModule`, `Printer` and `SensorsAndIndicators` are no longer accepted, verification has two levels, and lab templates exist for each vendor. Read `docs/deployment/AGENT-INSTALLER-REMEDIATION.md` first; where this guide differs, that document wins.

Date: 2026-12-11. Target: one Diebold Nixdorf DN200V lab ATM (ProBase, Windows 10 21H2, 32-bit XFS stack). Companion document: `docs/xfs-platform/DN-LAB-PILOT-TEST-PLAN.md`.

**What has and has not been verified.** The MSI was built and rehearsed (install, upgrade, downgrade refusal, uninstall) on a Windows CI runner, workflow `agent-msi`, run 48822566547. The Agent EXE ran on the DN200V in console mode for about a minute (test of 2026-12-11, 4 of 4 devices connected). **Nothing in this guide has been run as a Windows service on the DN200V, and the install, verify and rollback PowerShell scripts have not run on an ATM.** The first lab visit is the test of this guide. Treat every step as a test, and write down what differs.

## 1. Which package to use

| Package | File | Use it for | Installs a service | Needs admin | Tested |
|---|---|---|---|---|---|
| **MSI** | `ATM360-agent-<version>-win-x86.msi` plus `.sha256` | The pilot install path: service, upgrade, rollback, uninstall | Yes (`ATM360Agent`, LocalSystem, delayed auto start set by the install script) | Yes | CI only |
| **EXE** | `ATM360.Agent.exe` (self-contained, x86) | Quick console run to see events; or a test service created by hand with `sc.exe` | Only if you create it | Console: no. Service: yes | DN200V console run |
| **ZIP** | `ATM360-agent-<version>.zip` (staged tree: `agent\` and `scripts\`) or the earlier `ATM360-Agent-DN200V-test.zip` | Carrying the files to the ATM without the MSI; the source of the EXE | No | No to unzip | DN200V (test zip) |

Rule of thumb: **MSI for everything in the pilot test plan; EXE or test ZIP only for the first service-mode check if the MSI is not at hand, and for quick console runs.** Never have the MSI install and a hand-made test service on the same machine at the same time (same service name rules, see 6.3).

## 2. Details to collect before the visit

| Item | Why | Value for this ATM (fill in) |
|---|---|---|
| ATM id (becomes `Agent:AgentId`, 1 to 32 letters, digits, `-`, `_`) | Journal and heartbeat identity | e.g. `ADB0XXXX` or a lab id |
| Model, firmware, ProBase version, ATM application version | Certification D1 (`DN-GEN-003`) | |
| Windows build, PowerShell version (`$PSVersionTable`) | Installer scripts need 5.1 or later | 10.0.19044 expected |
| Local administrator account and whether application control (allow-listing) is active | Install and run the EXE and scripts | |
| Logical service names to monitor (from `ATM360.Agent.exe --discover-devices`) | Device list | DN_SecDipCardRdr, DN_CdmRm4V (CDM), DN_CimRm4V (CIM), DN_PtrRcpt, DN_SystemCtrlInt (proven on the DN200V) |
| XFS manager DLL path | Discovery finds it; override only if not | `C:\ProBase\bin\msxfs.dll` |
| Maintenance window and ATM state (out of service) | Safety | |
| DN specialist contact | Header comparison, restart permission, ProBase restart | |
| Whether the ATM may reach the ATM360 server | Lab runs with the transport **off**; no network needed | none |
| Free disk on C: | Journal (1 GB cap), logs (14 days) | at least 3 GB |
| Test cards, test notes, an operator for the transaction test | Test plan | |

Not needed for the lab: client certificate, server URL, SQL access, outbound firewall rules. If you later turn the transport on, the certificate must be in `LocalMachine\My` and the URL must be HTTPS (the install script refuses anything else).

## 3. Getting the files

### 3.1 From the CI build (no build tools needed)

1. GitHub, repository `y2jsathish/ATM360`, Actions, workflow **agent-msi**, open a green run (for example run 48822566547) and download the artifact **agent-msi** (about 130 MB).
2. Or with the GitHub CLI: `gh run download 48822566547 -R y2jsathish/ATM360 -n agent-msi -D .\agent-msi`.
3. The artifact holds two builds so that upgrade can be tested: `ATM360-agent-0.1.0-ci.<n>-win-x86.msi` and `ATM360-agent-0.2.0-ci.<n>-win-x86.msi`, each with `.sha256`, a staged-tree `.zip`, and the `msi-logs` folder from the CI rehearsal. Artifacts expire after 90 days; start a fresh run with `gh workflow run agent-msi.yml -R y2jsathish/ATM360` (or the Actions page, Run workflow).
4. The CI MSIs are **unsigned** and carry a `-ci.<n>` tag in the file name only (Windows Installer sees `0.1.0` and `0.2.0`).

### 3.2 Build it yourself (Windows build PC, not the ATM)

Needs: .NET 10 SDK, `dotnet tool install --global wix --version 5.0.2`, the repository.

```powershell
.\deploy\atm\Build-AgentOnlyPackage.ps1 -Version 0.1.0-lab.1 -OutputRoot C:\build\out
# upgrade candidate for the test:
.\deploy\atm\Build-AgentOnlyPackage.ps1 -Version 0.2.0-lab.1 -OutputRoot C:\build\out
```

Outputs per version: `ATM360-agent-<v>\` (staged tree), `ATM360-agent-<v>.zip`, `ATM360-agent-<v>-win-x86.msi`, `...msi.sha256`. Add `-NoMsi` for the tree and zip only, `-DryRun` to print the plan.

### 3.3 Raw EXE only

`dotnet publish src\Host\ATM360.Agent\ATM360.Agent.csproj -c Release -r win-x86 --self-contained true -o out\agent` (build the Agent project only; the field notes say not to build the root `ATM360.sln` for this). The folder `out\agent` is the EXE package: copy the whole folder (a partial copy failed on the DN200V before: missing `System.Runtime.Numerics.dll`).

### 3.4 Check what you have

```powershell
Get-FileHash .\ATM360-agent-0.1.0-ci.<n>-win-x86.msi -Algorithm SHA256   # must equal the hash in the .sha256 file
Get-AuthenticodeSignature .\*.msi                                         # NotSigned is expected for lab builds
```

Copy to the ATM by the approved route (for example `C:\ATM360\install\`). Keep the `.sha256` file beside the MSI: the install script checks it.

## 4. Preparing the ATM (all packages)

1. ATM out of service, ATM application stopped or at idle as the DN specialist directs. Do not run the XFS Explorer and the Agent at the same time (the Explorer opens the same services).
2. Open **elevated Windows PowerShell 5.1** (the shell on the ATM). Check `$PSVersionTable.PSVersion` (5.1 or later) and `Get-ExecutionPolicy`. If scripts are blocked, do not unblock them and do not lower the policy: use a package whose scripts are signed by a certificate this ATM trusts (see `docs/deployment/AGENT-INSTALLER-REMEDIATION.md`, section 5). CI builds are unsigned and only for machines where your security owner has approved that.
3. Baseline (before touching anything): `Get-Service ATM360Agent -ErrorAction SilentlyContinue` (must not exist), `Test-Path "$env:ProgramData\ATM360"`, free space, screenshot of the ATM application state, a copy of `HKU\.DEFAULT\XFS\LOGICAL_SERVICES` (reg export) for the record.
4. Make an evidence folder, for example `C:\ATM360Evidence\<date>\`. Everything below that says "collect" copies into it.

## 5. Site configuration (used by MSI and service)

The MSI installs defaults (`appsettings.json`, no devices). The site file `C:\ProgramData\ATM360\appsettings.Local.json` is written by the install script from the file you pass with `-ConfigPath`. Settings are read in this order: `appsettings.json`, `%ProgramData%\ATM360\appsettings.Local.json`, environment variables with prefix `ATM360_`, command line.

### 5.1 Lab configuration for the DN200V

Save as `C:\ATM360\install\DN200V-lab.appsettings.json` (change `AgentId`):

```json
{
  "Agent": { "AgentId": "ADB0XXXX" },
  "Transport": { "Enabled": false },
  "RemoteOperations": { "Agent": { "Enabled": false } },
  "Xfs": { "AppId": "ATM360", "DefaultCallTimeout": "00:00:10", "DiscoveryMode": "Auto" },
  "Monitoring": {
    "DefaultPollInterval": "00:00:30",
    "PollIntervals": { "CardReader": "00:00:02", "Siu": "00:00:05" },
    "Devices": [
      { "DeviceId": "CARD",    "DeviceClass": "CardReader",     "LogicalName": "DN_SecDipCardRdr" },
      { "DeviceId": "CDM",     "DeviceClass": "CashDispenser",  "LogicalName": "DN_CdmRm4V" },
      { "DeviceId": "CIM",     "DeviceClass": "CashAcceptor",   "LogicalName": "DN_CimRm4V" },
      { "DeviceId": "RECEIPT", "DeviceClass": "ReceiptPrinter", "LogicalName": "DN_PtrRcpt" },
      { "DeviceId": "SIU",     "DeviceClass": "Siu",            "LogicalName": "DN_SystemCtrlInt" }
    ]
  },
  "EventProcessing": { "JournalRetention": "7.00:00:00", "JournalMaxTotalBytes": 1073741824 }
}
```

Notes that matter:
- This is the device list that ran on the DN200V (test zip), with two changes: no fixed data directory (the MSI uses `C:\ProgramData\ATM360`) and a shorter card reader poll. The 30 s default would miss a card that is inserted and removed within seconds; 2 s is the lab value for the card reader test. The test zip used 5 s for every device.
- **Leave the PIN services out** (`DN_EPPV8`, `DN_PinRm4V`) for the first install: their status read failed in the capability matrix, and `DN_PinRm4V` was permanently Busy.
- `--discover-devices` offers `CashDispenser` for a CDM service and `CashAcceptor` for a CIM service. A CIM service must be `CashAcceptor`: configured as `CashDispenser` or `CashRecycler` it is queried with the CDM category and answers InvalidCategory (-19), which was the first DN200V CIM defect (see `docs/deployment/CIM-ROOT-CAUSE-ANALYSIS.md`).
- Class decoders stay off (`Xfs:Events:ClassDecoders` unset). Do not enable them (see the test plan, EV section).
- No secrets in the file: the install script rejects keys containing password, secret, token, apikey, connectionstring or privatekey.

### 5.2 Check it before installing

On the ATM, with the EXE from any package: `ATM360.Agent.exe --validate-config "--Agent:DataDirectory=C:\ProgramData\ATM360"` (exit 0 = valid, 78 = invalid) and `ATM360.Agent.exe --discover-devices` (read-only; prints the logical services and a snippet). Run `--discover-devices` once as your admin account and once as SYSTEM (section 7.4); the lists must match.

## 6. Installation steps

### 6.1 MSI (the pilot path)

Step 1. Dry run (changes nothing):

```powershell
cd C:\ATM360\install
.\scripts\Install-Atm360AgentOnly.ps1 -MsiPath .\ATM360-agent-0.1.0-ci.<n>-win-x86.msi -ConfigPath .\DN200V-lab.appsettings.json -DryRun
```

(The scripts are in the staged-tree zip under `scripts\`; copy that folder too. They are also inside the installed MSI at `C:\Program Files (x86)\ATM360\Agent\scripts`.)

Step 2. Install:

```powershell
.\scripts\Install-Atm360AgentOnly.ps1 -MsiPath .\ATM360-agent-0.1.0-ci.<n>-win-x86.msi -ConfigPath .\DN200V-lab.appsettings.json
```

What it does, in order: checks the MSI against its `.sha256` and the configuration against rules AGT-001 to AGT-006 (nothing changes if either fails); records the current state for rollback; writes `C:\ProgramData\ATM360\appsettings.Local.json`; runs `msiexec /i ... /qn` with a verbose log under `C:\ProgramData\ATM360\logs`; runs `ATM360.Agent.exe --validate-config`; creates the event log source `ATM360 Agent`; sets delayed automatic start and restart recovery (1, 5, 15 minutes); starts the service; runs the health check until it passes or 90 seconds pass; **rolls back automatically** if it does not (use `-SkipRollbackOnFailure` to keep a failed install for diagnosis).

Step 3. Verify:

```powershell
.\scripts\Verify-Atm360AgentOnly.ps1          # exit 0 = no FAIL
Get-Service ATM360Agent
sc.exe qc ATM360Agent                          # START_TYPE AUTO_START (DELAYED), SERVICE_START_NAME LocalSystem
sc.exe qfailure ATM360Agent                    # RESTART actions 1, 5, 15 minutes
Get-Content C:\ProgramData\ATM360\heartbeat.json
```

Expected: `Verify` all PASS (WARN for no transport is expected), service Running, heartbeat state `Running`, `Devices.Connected` = number of devices, `Events.DurableJournal` true.

Step 4. Evidence: copy `C:\ProgramData\ATM360\logs\*`, `heartbeat.json`, the `journal` folder, `agent-msi-install-*.log`, the `Verify` output and the `sc qc` output.

**Upgrade** (MSI-02 in the test plan): put the second MSI beside the first and run the same install command with it. The MSI is a major upgrade: files are replaced, `C:\ProgramData\ATM360` (configuration, journal, logs) is kept, the previous MSI is kept under `C:\ProgramData\ATM360\installers\0.1.0`. Check `Verify`, version `HKLM\SOFTWARE\WOW6432Node\ATM360\AgentOnly\Version` = 0.2.0, same configuration, journal sequence continues.

**Downgrade** is refused by Windows Installer by design (use rollback).

**Rollback**: `.\scripts\Rollback-Atm360AgentOnly.ps1 -DryRun` first, then without `-DryRun` (asks for confirmation; `-Automatic` skips it). It stops the service, uninstalls the current MSI (data kept), installs the previous MSI from `installers\<version>`, restores the saved configuration, re-applies service settings, starts, verifies. If the previous MSI is missing it says so and leaves the ATM **without** the Agent: keep a copy of the previous MSI.

**Uninstall**: `.\scripts\Uninstall-Atm360AgentOnly.ps1` (keeps `C:\ProgramData\ATM360`), add `-RemoveData` to delete logs, journal and settings after you have collected evidence. It does not touch certificates, the ATM application or XFS.

### 6.2 EXE (console, no installation)

1. Unzip the package (6.3) or copy the `out\agent` folder to `C:\ATM360-Agent` (whole folder).
2. `cd C:\ATM360-Agent`; put a configuration in `appsettings.json` there, or pass settings on the command line. For a test data folder: `ATM360.Agent.exe --Agent:DataDirectory=C:\ATM360-AgentTest`. The proven DN200V `appsettings.json` is inside `ATM360-Agent-DN200V-test.zip`.
3. `ATM360.Agent.exe --validate-config`, then `ATM360.Agent.exe` (or `--console`). Leave it running. Open and close the safe door; put a card in and take it out; pull and push the dispenser.
4. Stop with Ctrl+C. Logs: `<DataDirectory>\logs\agent-YYYYMMDD.log`; journal: `<DataDirectory>\journal\`; `heartbeat.json` in the data directory.
5. Console mode runs under **your** account in **your** session. It does not prove that the service works (section 7).

### 6.3 ZIP

- **`ATM360-agent-<version>.zip` (from the build or CI):** contains `agent\` (the EXE, its libraries, `appsettings.json`, `SHA256SUMS.txt`) and `scripts\`. Unzip to `C:\ATM360\<version>\`. Use `agent\ATM360.Agent.exe` for the EXE path above, and `scripts\` for the MSI path. It is not an installer by itself.
- **`ATM360-Agent-DN200V-test.zip` (project files, `atm360/agent`):** the build that ran on the DN200V; the Agent with a ready device list for the four DN devices and `DataDirectory = C:\ATM360-AgentTest`. Contains no installer or scripts. It predates later commits; use it for a first console or test-service run only.
- Verify the zip file's integrity the same way (`Get-FileHash` against the published `.sha256` where one exists).

**Test service from the EXE (service-mode check without the MSI, section 7 of the test plan):**

```powershell
sc.exe create ATM360AgentTest binPath= "C:\ATM360-Agent\ATM360.Agent.exe" start= demand obj= LocalSystem DisplayName= "ATM360 Agent (test)"
sc.exe start ATM360AgentTest
...
sc.exe stop ATM360AgentTest
sc.exe delete ATM360AgentTest
```

Use a different service name from the MSI's `ATM360Agent`. Delete the test service before installing the MSI. The EXE reads the configuration as in 6.2 (for a service, `appsettings.json` beside the EXE and `C:\ProgramData\ATM360\appsettings.Local.json`).

## 7. Files, folders and accounts

| What | Where |
|---|---|
| Program files (MSI) | `C:\Program Files (x86)\ATM360\Agent\` (EXE, libraries, `appsettings.json`, `SHA256SUMS.txt`, `scripts\`) |
| Service | `ATM360Agent`, own process, LocalSystem, delayed automatic start (set by the install script), restart on failure 1, 5, 15 min |
| Site configuration | `C:\ProgramData\ATM360\appsettings.Local.json` |
| Logs | `C:\ProgramData\ATM360\logs\agent-YYYYMMDD.log` (daily, 14 days, 50 MB cap per file); MSI logs `agent-msi-*.log` |
| Windows Event Log | Application log, source `ATM360 Agent`, warnings and above |
| Event journal | `C:\ProgramData\ATM360\journal\` (JSON lines, 7 days or 1 GB) |
| Heartbeat | `C:\ProgramData\ATM360\heartbeat.json` (every 30 s) |
| Previous MSIs | `C:\ProgramData\ATM360\installers\<version>\` |
| Rollback state | `C:\ProgramData\ATM360\rollback\agent-only-state.json` |
| Version key | `HKLM\SOFTWARE\WOW6432Node\ATM360\AgentOnly\Version` |
| Network | None in the lab (transport off). No inbound ports. |
| Read-only guarantee | Execute is disabled in code and cannot be switched on by a setting; no device locks; no PIN or card data is read (see the audit, workstream 7) |

## 8. Common problems

| Symptom | Likely cause | Action |
|---|---|---|
| Install script stops: configuration not acceptable | Rule AGT-001 to AGT-006 failed | Read the rule id; fix the JSON; nothing was changed |
| "MSI does not match its .sha256" | Corrupt or modified copy | Copy again; do not install |
| `msiexec` exit 1603 | Lab MSI present, or file in use | Check `agent-msi-install-*.log`; uninstall the lab package; stop the service |
| Service starts, `heartbeat` stays `Degraded` ("XFS manager has not started") | Normal for the first seconds; if it persists, the XFS manager did not start | Check log for `-47`, DLL not found, or no logical services; compare `--discover-devices` as SYSTEM |
| 0 devices connected under the service but console run worked | LocalSystem sees a different registry view or environment | Test plan LS-03 to LS-06; record and stop |
| Devices connect but no events under the service | Window messages from the XFS manager do not reach a session 0 window | Test plan failure mode F3; run the Agent in the console session for the pilot and report |
| Verify: `SVC-002` or `SVC-003` FAIL | Service settings not applied | Re-run the install script, or `sc.exe config ATM360Agent start= delayed-auto` and `sc.exe failure ATM360Agent reset= 86400 actions= restart/60000/restart/300000/restart/900000` |
| ATM application errors after install | Any | **Stop the service**, collect logs, report; see the stop rule in the test plan |

## 9. Safety rules for the visit

1. Lab ATM or an ATM out of service, with the ATM application owner's approval.
2. Explorer and Agent never at the same time.
3. Stop the Agent service before any physical card, jam or cassette test that the test plan does not explicitly run with it.
4. No test with a real customer card. No change to the ATM application, ProBase or XFS configuration.
5. If anything unexpected happens on the ATM application side, run `Stop-Service ATM360Agent`, collect evidence and stop.
