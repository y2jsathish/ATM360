# ATM360 Agent-only MSI (Workstream 4)

Date: 2026-12-11. Builds on the Phase 19 ATM package (`deploy/atm`, `INSTALLERS.md`). **Nothing here was built, installed or run.** The environment that wrote it has no Windows, no WiX, no .NET SDK and no PowerShell; the offline tests (`deploy/atm/tests/Test-AgentOnlyPackage.ps1`) are run by CI, and that is the only check so far. Treat the first build and the first install on a spare ATM as tests.

## What it is

`ATM360-agent-<version>-win-x86.msi`: the production ATM package. The lab MSI contains the Agent plus the XFS Explorer, the vendor certification tool, `vendor-lab` and scripts; this one contains the Agent only.

| In the MSI | Not in the MSI (the build fails if any is staged) |
|---|---|
| `ATM360.Agent.exe` and its self-contained win-x86 publish, default `appsettings.json` | XFS Explorer, vendor certification tool, XFS simulator, `vendor-lab`, certificate generators, sample data |
| `scripts\`: install, verify, rollback, uninstall, common helpers, example site configuration | |
| Service `ATM360Agent` (LocalSystem, own process, start type *demand*) | |
| `ProgramData\ATM360` (kept on uninstall), `HKLM\SOFTWARE\ATM360\AgentOnly\Version` | |
| `SHA256SUMS.txt` of every installed file | |

## Installer structure

| File | Role |
|---|---|
| `deploy/atm/installer/Atm360Agent.wxs` | WiX v4/v5 source: MajorUpgrade with its own `UpgradeCode`, files, the service, the data folder, the version key, a launch condition that refuses a machine with the lab MSI |
| `deploy/atm/installer/Atm360Lab.wxs` | One change: refuses a machine with the Agent-only MSI (same service name; the two are mutually exclusive) |
| `deploy/atm/Build-AgentOnlyPackage.ps1` | `dotnet publish` of the Agent only, stage, check no lab content, write hashes, zip, `wix build` (with `-DryRun`, `-NoMsi`) |
| `deploy/atm/Install-Atm360AgentOnly.ps1` | Install or upgrade with validation before and health verification after |
| `deploy/atm/Verify-Atm360AgentOnly.ps1` | Health check, read-only |
| `deploy/atm/Rollback-Atm360AgentOnly.ps1`, `Uninstall-Atm360AgentOnly.ps1` | Go back, or remove |
| `deploy/atm/_AgentOnlyCommon.ps1`, `appsettings.AgentOnly.example.json` | Configuration guard, layout check, example |

The MSI itself does nothing risky: it copies files and registers the service without starting it. Configuration, certificate checks, delayed start, recovery actions and starting the service are done by `Install-Atm360AgentOnly.ps1`.

## Deployment guide

1. Build (Windows build agent, .NET 10 SDK, `dotnet tool install --global wix`): `deploy\atm\Build-AgentOnlyPackage.ps1`. Output `out\ATM360-agent-<v>\`, a zip, `ATM360-agent-<v>-win-x86.msi` and its `.sha256`. **Sign the executables and the MSI** in your pipeline first; signing is not done here.
2. Prepare per-ATM configuration from `appsettings.AgentOnly.example.json`: `AgentId`, `Transport` (HTTPS, certificate thumbprint, no secrets), the monitored devices. On a machine that has the Agent already, `ATM360.Agent.exe --discover-devices` lists the XFS logical names.
3. Import the ATM's client certificate (with its private key) into `LocalMachine\My`. The package never carries keys.
4. Pilot: one spare ATM, then a few, then waves. On each: `.\Install-Atm360AgentOnly.ps1 -MsiPath <msi> -ConfigPath <config>`.
5. Confirm on the server that the terminal's heartbeat arrives.

## What the install script does, in order

1. Checks the MSI against its `.sha256` and the configuration against the production guard (`AGT-001` to `AGT-006`: agent id, HTTPS and certificate thumbprint when the transport is on, no secret-like keys, devices with logical names, remote operations never without a transport). It also requires the certificate to be in the store. **Nothing is changed if any check fails.**
2. Records the installed version, its MSI (kept under `ProgramData\ATM360\installers\<version>`) and the current configuration in `rollback\agent-only-state.json`.
3. Writes the site configuration (atomic replace), runs `msiexec /qn`, runs `ATM360.Agent.exe --validate-config`, sets delayed automatic start and restart recovery (1, 5, 15 minutes), starts the service.
4. Runs the health verification until it passes or the timeout ends. On failure it rolls back by itself unless `-SkipRollbackOnFailure`.

## Upgrade path

Install a newer MSI with the same script. The MSI is a major upgrade (same `UpgradeCode`): files are replaced, `ProgramData` (configuration, journal, logs) is untouched, downgrades are refused by Windows Installer. Do it in waves; the upgrade is not applied to the whole estate at once. Pause a wave when more than the agreed share of machines fail verification.

## Rollback path

| Situation | What happens |
|---|---|
| MSI install fails | Windows Installer rolls back by itself |
| Health verification fails after install | `Rollback-Atm360AgentOnly.ps1 -Automatic`: stop, uninstall the current MSI (data kept), install the previous MSI from `installers\<version>`, restore the previous configuration, delayed start, start, verify |
| First install fails | There is nothing to go back to: the product is removed, data and logs are kept |
| Later decision to go back | Run `Rollback-Atm360AgentOnly.ps1` by hand (asks for confirmation; `-WhatIf` and `-DryRun` available) |

The previous MSI must still be in `installers\<version>`; if it is missing the script says so and leaves the machine without the Agent rather than guessing. The database is never touched by the ATM package.

## Health verification

`Verify-Atm360AgentOnly.ps1` (exit code 0 means no FAIL): Agent present and no lab content; file hashes against `SHA256SUMS.txt`; configuration guard; service installed, running, delayed start, recovery; `heartbeat.json` in state Running and fresh (120 s by default). Run it after every install, upgrade and rollback, and on a schedule if your tooling allows.

## Recommendations still open

| # | Project | File | Class | Change | Reason | Effort (days) |
|---|---|---|---|---|---|---|
| A1 | deploy/installers | `New-ReleaseLayout.ps1`, `_ReleaseCommon.ps1`, `tests/Test-Release.ps1` | release layout | Add the Agent-only package to the release layout, the manifest and the upgrade and rollback plans | It is built by its own script today and is not part of the offline or upgrade packages | 1 |
| A2 | ATM360.Agent | `ATM360.Agent.csproj`, publish profile | n/a | First real build on Windows: confirm `win-x86 --self-contained` output size, that WiX harvesting works as written, that the service starts | None of it has ever been compiled | 1 |
| A3 | pipelines | `.github/workflows/release.yml`, `azure-pipelines.yml` | release job | Build, sign and publish the MSI; sign `ATM360.Agent.exe` | Signing is a deliberate gap | 1 |
| A4 | deploy/atm | `Install-Atm360AgentOnly.ps1` | n/a | Add a `-CertificateThumbprint`-only mode that generates the site configuration from the vendor profile and `--discover-devices` output | Removes hand-written configuration per ATM | 2 |
| A5 | deploy/atm | rehearsal | n/a | Rehearse install, upgrade, rollback and uninstall on a spare ATM image with the ATM application running | The rollback path has never been run | 1.5 |

## Not verified

Building the MSI, `<Files>` harvesting, `Exclude`, `Launch` and `RegistrySearch` syntax against WiX v4/v5 (written from the documentation, as the lab MSI was), installing, upgrading, rolling back, running the scripts on Windows PowerShell 5.1 (CI runs them on PowerShell 7), signing, and anything on a real ATM.
