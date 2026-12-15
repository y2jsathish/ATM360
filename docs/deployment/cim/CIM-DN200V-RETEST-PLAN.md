# CIM retest on the DN200V

Passive only. No cash transaction is needed. If the lab engineer approves one, record type, time, before and after counters, XFS events and ATM360 status changes. Never record PAN, PIN, track or account data.

## Before the upgrade
1. Copy `C:\ProgramData\ATM360\logs`, the event journal, the heartbeat file and `appsettings.Local.json` to a dated folder off the ATM.
2. Keep the working `ATM360-agent-0.1.0-ci.2-win-x86.msi` and its `.sha256`. Do not overwrite it.
3. Confirm the rollback script exists in the new package and the old MSI is reachable.

## Configuration change (the real fix on the field site)
In `appsettings.Local.json` set the CIM device to:
`{ "DeviceId": "DN200V-CIM", "AtmId": "<same AtmId as the others>", "DeviceClass": "CashAcceptor", "LogicalName": "DN_CimRm4V" }`
Leave the CDM device as `CashDispenser` on `DN_CdmRm4V`. Do not use `CashRecycler` for a CIM-only logical name. Five devices in total.

## Upgrade
Use the new package's `Install-Atm360AgentOnly.ps1` (preflight runs the Agent's own `--validate-config`; it rolls back on failure). Verify the SHA256 first.

## Verify (each item is evidence to capture)
1. Service `ATM360Agent` runs as LocalSystem.
2. Heartbeat: `Xfs.Started=true`; `Devices.Total=5`, `Connected=5`, `Unreachable=0`; `Diagnostics.FailedDevices=0`; `Diagnostics.MonitoringLevel=Operational`.
3. Log: no `InvalidCategory` for `DN_CimRm4V`; no repeated "rebuilding session".
4. The CIM device status shows state, safe door and acceptor with raw codes. Compare with the DN native tool for the same moment.
5. IDC, CDM, PTR and SIU unchanged against the earlier run.
6. Event journal still being written; open and close the safe door and confirm the transition is recorded.
7. Agent restart: stop and start the service; devices reconnect without leftover sessions.

## If the CIM still reports an error
Expected and acceptable outcomes are explicit: `Misconfigured` with the exact XFS reason in `Diagnostics.FailedDeviceReasons`, while the other four stay Connected, and no rebuild loop. Send the heartbeat file and log. A CIM category mismatch on the DN service would mean 1301 is not the DN status category; that needs the DN `XFSCIM.H` values.

## Not covered by this retest
CIM cash units, counts, denominations, reject/retract counters and CIM events are **not implemented**. Compare those against the DN tool only after the DN CIM constants and structures are supplied.

## Rollback
Run `Rollback-Atm360AgentOnly.ps1` from the installed scripts folder; it validates the previous MSI first and restores the previous configuration. Details in the installation guide.
