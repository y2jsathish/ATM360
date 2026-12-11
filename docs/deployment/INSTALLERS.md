# Installers and packages

Phase 19, PR 5. What exists, how each is built, installed, upgraded and rolled back, and what has not been proven. **No installer has been built or run.** The environment that wrote them has no Windows, no WiX and no .NET SDK. Everything below is source plus offline-tested scripts.

| # | Package | Form | Built by | Installed by |
|---|---|---|---|---|
| 1 | Developer ZIP | zip (no MSI, on purpose) | `deploy/dev/Build-DevPackage.ps1` | `Setup-DevWorkstation.ps1` |
| 2 | ATM MSI (lab) | MSI x86 + staged zip | `deploy/atm/Build-AtmPackage.ps1` | `Install-Atm360Lab.ps1` (silent) |
| 3 | Server MSI | MSI x64, file layout only + zip | `deploy/server/Publish-Atm360Server.ps1` | MSI lays files; `Install-Atm360Server.ps1` configures IIS |
| 4 | Offline package | zip | `deploy/installers/New-OfflinePackage.ps1` | `Verify-ReleasePackage.ps1`, then the runbook |
| 5 | Upgrade package | zip: plan + changed artifacts | `New-ReleasePlanPackage.ps1 -Direction Upgrade` | Follow `UPGRADE-PLAN.md` |
| 6 | Rollback package | zip: plan + the older artifacts | `New-ReleasePlanPackage.ps1 -Direction Rollback` | Follow `ROLLBACK-PLAN.md` |

All are produced together by `deploy/installers/New-ReleaseLayout.ps1` (pipelines run it).

## 1. Developer ZIP
Scripts, compose file, config template, `db/`, guide. No source, binaries, certificates or passwords (a test fails if a `.pfx` or password file gets in). See `DEV-PACKAGE.md`.

## 2. ATM MSI (lab)
`ATM360-lab-<v>-win-x86.msi`: Agent, XFS Explorer, vendor certification tool, `vendor-lab`, scripts, in `Program Files (x86)\ATM360\Lab`. The 32-bit service `ATM360Agent` is registered with start type *demand*, so a bare `msiexec` never leaves a configured-looking but unconfigured service running.

| Need | How |
|---|---|
| Silent | `msiexec /i <msi> /qn /norestart /l*v install.log`, but use `Install-Atm360Lab.ps1`, which checks the certificate and lab restrictions first, writes configuration, starts the service and verifies health |
| Upgrade | Install a newer MSI the same way (major upgrade, same UpgradeCode); data and site configuration are kept; downgrades are refused by design |
| Rollback | Failed install: Windows Installer rolls back itself. Failed health check: automatic `Rollback-Atm360Lab.ps1`. Manual: the same script (uninstall current, reinstall the previous MSI kept in `ProgramData\ATM360\installers`) |
| Uninstall | `Uninstall-Atm360Lab.ps1` (data kept unless `-RemoveData`) |

**Not built: a lean production-ATM Agent-only MSI.** The lab MSI contains the Agent plus lab tools. Production ATMs today use `deploy/windows/Install-Atm360Agent.ps1` with the Agent publish. If you want an Agent-only MSI, it is a small variant of `Atm360Lab.wxs` (drop the Explorer and certification folders); say so and I will add it.

## 3. Server MSI
`ATM360-server-<v>-win-x64.msi` installs the server package under `C:\Program Files\ATM360\Server` and nothing else: no IIS sites, no certificates, no configuration, no database. That is deliberate: every security-relevant step stays in `Install-Atm360Server.ps1`, which validates before it changes anything and can be dry-run. An upgraded MSI changes nothing in production until that script is run again. Use the zip instead if you do not want an MSI.

## 4. Offline package
The release layout plus `prerequisites\` (.NET Hosting Bundle, sqlcmd, optional PowerShell 7) and `Verify-ReleasePackage.ps1`. `prerequisites.json` lists what must be brought in; **nothing is downloaded by any script**. You download on a connected machine, check each file against the publisher's value, record the SHA-256 in `expectedSha256`, and the builder then refuses a mismatch. Offline is for deploying a release; building one still needs NuGet and the SDK. ATM and lab installers are self-contained and need nothing else.

## 5. Upgrade package
Built from two release manifests. Contains the new artifacts **that differ** (by SHA-256) and `UPGRADE-PLAN.md/json`: before-checks, database (skipped if the database package is unchanged, but still validated), user-site nodes one at a time, agent site last, ATM or lab waves, smoke tests. Every step has a command, a check and what to do if it fails. The plan is a document, not an orchestrator: a person confirms each check.

## 6. Rollback package
Built the same way in the other direction and carrying the **older** artifacts, so a rollback does not depend on the artifact store being reachable during an incident. Order: agent site, then user nodes, then ATMs or lab machines newest wave first. **The database restore is last and deliberate**: scripts 11 to 29 only add objects, so the previous release runs against the new schema; restoring the pre-upgrade backup loses everything written since, and needs all sites and agents stopped first.

## 7. Integrity and trust
Every package has `SHA256SUMS.txt`; `Verify-ReleasePackage.ps1` fails on a changed, missing or unlisted file. MSIs have a `.sha256` that `Install-Atm360Lab.ps1` checks. Hashes prove a copy is intact, not that it is authentic: **signing is not done** (see `DEVOPS-PIPELINE.md`, section 5).

## 8. What was verified, what was not
Verified offline (Linux, PowerShell 7.4): the plan logic and package contents (`Test-Release.ps1`), the per-package scripts (their own tests), and that all WiX sources are well-formed XML with the intended shape. **Not verified:** building either MSI (the `<Files>` harvest, `ServiceInstall` and `Exclude` syntax follow WiX v4 documentation and have never been compiled), installing, upgrading or uninstalling one, `dotnet publish` of any project, signing, and any of it on real ATMs.
