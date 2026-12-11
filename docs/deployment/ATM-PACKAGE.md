# ATM lab machine package

Phase 19, PR 3. Purpose: validate ATM360 against **real ATMs** in a lab: DN (Diebold Nixdorf), NCR, Hyosung, GRG and OKI. It extends what exists (`deploy/windows` agent scripts, `tools/XfsExplorer`, `vendor-lab`, the `ATM360.VendorCertification` CLI) and changes no application code.

## 1. Contents

| Component | Installed to | Notes |
|---|---|---|
| ATM360 Agent | `C:\Program Files (x86)\ATM360\Lab\Agent` | 32-bit Windows service `ATM360Agent`, self-contained (no .NET install on the ATM) |
| XFS Explorer | `...\Lab\XfsExplorer` | WPF, x86, read-only. Interactive: it is a tool for an engineer at the machine, not a service |
| Vendor certification tool | `...\Lab\VendorCertification` | The `ATM360.VendorCertification` CLI (`validate`, `report`, `init`, `add-evidence`). There is no separate "runner" project |
| `vendor-lab` templates | `...\Lab\vendor-lab` | Per-vendor folders and procedures, unchanged |
| Scripts | `...\Lab\scripts` | install, verify, rollback, uninstall, plus the existing `Install-Atm360Agent.ps1` |
| Site data | `C:\ProgramData\ATM360` | logs, event journal, heartbeat, `appsettings.Local.json`. **Kept on uninstall** |

## 2. What "read-only, no financial functions" means here, and what enforces it

| Rule | Enforced by | Checked by |
|---|---|---|
| The Explorer only reads | `ReadOnlyNativeApi` and the Explorer read-only policy in code (existing; 79 Explorer tests). Writes and `Execute` commands are refused | Package integrity: the installed Explorer must hash-match the package |
| The Agent only reads status | The Agent's device layer (status, events, no commands). Existing | Integrity check |
| The server cannot command the lab ATM | `RemoteOperations:Agent:Enabled=false` and `SelfHealing:Enabled=false`, written into the site configuration by the installer | `Verify-Atm360Lab.ps1` checks LAB-001 and LAB-002 on the **effective** configuration (site file over package defaults) |
| No shared secrets | The lab authenticates with a client certificate; configuration carries only its thumbprint | LAB-004 (thumbprint), LAB-005 (no `password`, `secret`, `token`, `connectionstring`, `privatekey` keys) |
| TLS only | `ServerUrl` must start with `https://` | LAB-003 |
| No private keys in packages | The package builder and installer never read or copy a key. The certificate must already be in `LocalMachine\My` | The installer refuses to proceed without it |

**Honest limit:** the Agent binary still contains the remote-operations code (the Agent project references it). The restriction is "disabled by configuration, verified by a check", not "removed from the binary". If your policy needs the code absent, that is a build change to the Agent project, which Phase 19 does not make. Run `Verify-Atm360Lab.ps1` before every lab session.

Nothing in this package moves cash, cards or money. The lab ATM's own application and XFS layer are not changed, started or stopped.

## 3. Certificate authentication

Per terminal: a client certificate whose subject is `CN=<TerminalId>`, issued by a CA the server trusts, in `LocalMachine\My` with its private key, with the Client Authentication usage. Obtaining it is a lab-CA step (Phase 15 guide, section 6); this package does not create production-style certificates. For a developer-only simulation use `deploy/dev/New-DevCertificates.ps1`; its output must never go to a real ATM.

`Install-Atm360Lab.ps1` checks, before it changes anything: the certificate exists, has a private key, is in date, allows client authentication, names the terminal, and chains to a trusted root (CERT-001 to CERT-006). It warns 30 days before expiry. Revocation is the server's job; an offline ATM cannot reach a CRL.

## 4. Vendors

| Vendor | `-Vendor` value | Lab state in this repository |
|---|---|---|
| Diebold Nixdorf | `DN` (maps to `DieboldNixdorf`) | Most complete: DN checklist and field findings from a DN200V. Certification verdict is still **NotCertified** (no lab results recorded) |
| NCR, Hyosung | `NCR`, `Hyosung` | Readiness review exists (`docs/xfs-platform/06-NCR-HYOSUNG-READINESS.md`); no field data |
| GRG, OKI | `GRG`, `OKI` | Templates and procedures exist; no field data |

The installer writes the standard five monitored devices (cash dispenser, card reader, receipt printer, PIN pad, SIU) for the chosen vendor. A machine with different devices needs its `Monitoring:Devices` edited, and then `Verify-Atm360Lab.ps1` again. Differences between vendors' status codes are found by the lab work in `vendor-lab`, not by this package.

## 5. Install, silent install, upgrade, rollback

All from an elevated PowerShell on the lab machine, from the `scripts` folder of the package.

```powershell
# silent install (MSI), certificate authentication
.\Install-Atm360Lab.ps1 -MsiPath .\ATM360-lab-1.0.0-win-x86.msi -TerminalId LAB0001 -Vendor NCR `
    -ServerUrl https://atm360-lab.example.bank/ -CertificateThumbprint <40 hex>

# offline lab machine: capture and certify locally, no server
.\Install-Atm360Lab.ps1 -MsiPath .\lab.msi -TerminalId LAB0002 -Vendor DN -OfflineLab

# no MSI yet: install from the staged tree
.\Install-Atm360Lab.ps1 -PackageFolder D:\ATM360-lab-1.0.0 -TerminalId LAB0001 -Vendor NCR -ServerUrl ... -CertificateThumbprint ...

.\Install-Atm360Lab.ps1 ... -DryRun            # print the plan, change nothing
.\Verify-Atm360Lab.ps1                         # health and lab restrictions, exit code 0/1
.\Rollback-Atm360Lab.ps1                       # back to the previous version
.\Uninstall-Atm360Lab.ps1 [-RemoveData]
```

Raw `msiexec /i ATM360-lab-<v>-win-x86.msi /qn /norestart /l*v install.log` also works (silent), but it leaves the machine **unconfigured with a stopped service**. Use the script.

| Need | How |
|---|---|
| Silent install | `msiexec /qn` is what the script runs; no UI at any point |
| Upgrade | Run the script with the newer MSI. The MSI is a major upgrade (same UpgradeCode); the site configuration and data are kept; the script records the old version, MSI and configuration first |
| Rollback | A failed install or upgrade is rolled back by the Windows Installer itself. A failed **health check** triggers `Rollback-Atm360Lab.ps1 -Automatic`. By hand: `Rollback-Atm360Lab.ps1`. It uninstalls the new version (Windows Installer blocks downgrades), reinstalls the kept previous MSI (`ProgramData\ATM360\installers\<version>`), restores the configuration and re-verifies. First install failed: the product is removed, data kept |
| Health verification | `Verify-Atm360Lab.ps1`: integrity hashes, files present, lab restrictions, certificate, service running with delayed start and recovery, heartbeat fresh (120 s) |
| Event journal | Kept across upgrade, rollback and uninstall. Check journal compatibility in the release notes before rolling back across a version that changed it |

## 6. Deployment steps for a lab machine

1. Confirm the machine is a lab ATM, not a customer-facing one, and that your application-control policy allows the (signed) package.
2. Import the terminal's client certificate with its private key into `LocalMachine\My`.
3. Copy the package to the machine; check `ATM360-lab-<v>-win-x86.msi.sha256` (the installer checks it too).
4. Run `Install-Atm360Lab.ps1 -DryRun`, read the plan, then run it without `-DryRun`.
5. `Verify-Atm360Lab.ps1` must show no FAIL. Confirm the terminal on the server (heartbeat) when online.
6. Work through `vendor-lab/<vendor>/procedure.md` with the Explorer; export, `add-evidence`, `validate`, `report`.
7. Record the result; do not edit captured evidence.

## 7. Build the package

On a Windows build machine with the .NET 10 SDK and the WiX tool (`dotnet tool install --global wix`):

```powershell
.\deploy\atm\Build-AtmPackage.ps1 -Version 1.0.0          # staged tree + MSI
.\deploy\atm\Build-AtmPackage.ps1 -Version 1.0.0 -NoMsi   # staged tree only
```

It publishes Agent, Explorer and the certification tool for `win-x86` self-contained, stages scripts and templates, writes `SHA256SUMS.txt`, and builds the MSI (three-field version; a pre-release tag stays in the file name). It signs nothing: sign executables and the MSI in your pipeline.

## 8. What was verified, and what was not

**Verified** (PowerShell 7.4, Linux): `deploy/atm/tests/Test-AtmPackage.ps1`, 13 tests. Configuration renders for all five vendors and passes its own guard; each lab restriction is rejected when broken (remote operations, self-healing, HTTP, missing thumbprint, secret-like key, bad JSON, package defaults); certificate rules against real generated certificates (good, wrong terminal, server-only usage, expired, near expiry, untrusted); heartbeat freshness; integrity hashing including tamper and missing files; installer argument rules and dry-run plan; rollback dry-run plans; build dry-run plan; the WiX file is well-formed with the intended service and upgrade settings. The scripts parse without errors.

**Not verified, and no installer was built or installed:**
- No MSI exists. `Atm360Lab.wxs` has never been through WiX. Its use of `<Files>` inside `<Directory>`, `ServiceInstall` and `Exclude` follows WiX v4 documentation from memory and may need small fixes on the first build.
- The .NET publishes (no SDK here), the 32-bit behaviour, `msiexec` upgrade and uninstall, the service and recovery settings (`sc.exe`), ACLs (`icacls`), the Windows certificate store paths, and the Windows PowerShell 5.1 behaviour of the scripts.
- The real install-verify-rollback sequence on any machine, and everything about real ATMs, vendor providers and application-control policy.
- The staged-tree install path reuses `Install-Atm360Agent.ps1` as written earlier; its run on Windows is equally unverified.

Rehearse install, upgrade, forced health-check failure (rollback) and uninstall on a spare lab machine before the first real lab session.
