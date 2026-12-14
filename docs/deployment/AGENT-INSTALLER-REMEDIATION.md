# ATM360 Agent installer remediation report

Date: 2026-12-14. Scope: the defects found in the first real Diebold Nixdorf DN200V install of ATM360.Agent (version 0.1.0-ci.2, service `ATM360Agent`, LocalSystem, win-x86). This is an implementation report, not a design: no architecture, Fleet Management, Remote Operations or transaction code was changed, and the Agent stays read-only (no `WFSExecute`).

**Read this first.** Everything below was written and tested in a Linux sandbox that has PowerShell 7 and the .NET 10 SDK, and no Windows. What ran, and what has not run, is listed in section 4. **The Windows-only parts (Windows PowerShell 5.1, the real MSI installs, the Windows service, Authenticode signing) have been written but are only proved by the `agent-msi` CI job on a Windows runner, and nothing has been run on the DN200V.** Section 4 says which result belongs to which bucket.

## 1. Root causes, from the code and the logs

| # | Defect | Cause found | Evidence | Confidence |
|---|---|---|---|---|
| 1 | Scripts blocked by PowerShell | The scripts were never signed, and a downloaded file carries `Zone.Identifier`. `RemoteSigned` blocks unsigned downloaded scripts. | Your field log; no signing code existed (`Build-AgentOnlyPackage.ps1` said "Nothing is signed"). | High |
| 2 | msiexec 1619 for `.\ATM360-…msi` | `Invoke-Msi` passed the path to `msiexec` with `Start-Process` unchanged. `Test-Path` resolves a relative path against the **PowerShell location**, but `msiexec` is started in the **process working directory**, which `Set-Location` does not change. So the file was found by the script and not by msiexec. The log note `1324 … 2: .` shows the installer working with `.` as the source folder, which is what a relative path produces. | Source (`Invoke-Msi`, `Install-Atm360AgentOnly.ps1`) and your log. **Not reproduced**: there is no Windows here. The CI test "relative path with spaces from a different process directory" is the first run that exercises it. | Medium to high |
| 3 | Dry run accepted `CashInModule`, `Printer`, `SensorsAndIndicators` | `Test-AgentOnlyConfiguration` did not check `DeviceClass` at all, and the lab guard (`Test-LabConfiguration`, rule LAB-006) held its own, wrong list (`Printer`, `Journal`, `Camera`, `Barcode`, `Deposit`). The Agent's `ConfigurationValidator` accepts only the `DeviceClass` enum. Two separate rule sets. | `deploy/atm/_AgentOnlyCommon.ps1`, `_AtmCommon.ps1`, `ConfigurationValidator.cs`, `Enums.cs`. | High |
| 4 | Health = Unknown | Expected for the first seconds, by design: `AgentStatusProvider` reports `Unknown` until `AgentHealthMonitor` has finished its first evaluation, and the heartbeat is written before that. It is **not** proof of a device problem and not proof of health. The heartbeat gave no reason and nothing else about hardware. | `Status.cs`, `Health.cs`, `Lifecycle.cs`. Whether your run left `Unknown` after 30 s cannot be told from here: check `Diagnostics.HealthReason` on the retest. | High (for the mechanism) |
| 5 | A device could be called Healthy before it was read | `DevicesHealthCheck` counted a device in `Connecting` or `Recovering` as readable. All devices still connecting would have scored Healthy. | `Health.cs`. Fixed and tested. | High |
| 6 | An invalid JSON site file crashed the Agent | `AgentProgram.RunAsync` did not catch `InvalidDataException`, which is what the configuration system throws for a file that is not JSON. | Found by a new test that failed before the fix. | Certain |
| 7 | Rollback could leave an ATM with no Agent | If a previous version was recorded but its MSI was missing, the old rollback uninstalled the current version first and only then warned. A failed first install left the failed attempt's site file active. | `Rollback-Atm360AgentOnly.ps1` (old). | High |

## 2. What changed

### 2.1 Installer scripts (`deploy/atm`)

| File | Function | Defect | Implementation | Tests |
|---|---|---|---|---|
| `_AtmCommon.ps1` | `Resolve-AbsolutePath` | 2 | Resolves against the PowerShell location, unquotes, refuses empty and invalid paths. | `Test-AgentInstallerOffline.ps1` (paths) |
| `_AtmCommon.ps1` | `Invoke-Msi` | 2 | Makes every `/i`, `/x`, `/a` path absolute and checks it exists. Product codes are left alone. Starts msiexec in `System32`. Quotes only through `ConvertTo-MsiArgument`. Keeps the verbose log. Retries 1618 (another install running) three times. On failure throws the code name, the meaning, the hint, the log path and the log lines that explain it, and puts the code in `Exception.Data['MsiExitCode']`. | offline (quoting, exit codes, log diagnosis); `Test-AgentOnlyInstaller.ps1` (a text file named `.msi` returns 1620 with the log kept) |
| `_AtmCommon.ps1` | `ConvertTo-MsiArgument` | 2 | Quotes values with spaces or `( ) & = ,`, protects a trailing backslash, **refuses** a value that holds a quote or control character, so an argument can never add arguments. | offline: injection attempt `a.msi" /x {…}` is refused |
| `_AtmCommon.ps1` | `Get-MsiExitCodeInfo` | 2 | One table for 0, 3010, 1641, 1601, 1602, 1603, 1605, 1618, 1619, 1620, 1624, 1625, 1633, 1638, 1639, 1925. 0 and 3010 (and 1641) succeed; the rest fail with a hint. Unknown codes are reported as `MSI_<n>`, not swallowed. | offline |
| `_AtmCommon.ps1` | `Test-MsiPackage` | 2 | File exists, is readable, is at least 4 KB, has the compound-file signature, opens as a Windows Installer database, has ProductName, ProductVersion, ProductCode (and UpgradeCode, Manufacturer), and the product name is `ATM360 Agent`. Never throws. | offline (missing, tiny, zeros); Windows (real MSI identity, corrupted header, unreadable file by ACL) |
| `_AgentOnlyCommon.ps1` | `Test-AgentOnlyConfiguration` | 3, 5 | Adds DeviceClass (AGT-007), unique DeviceId (AGT-008), AtmId equals AgentId (AGT-009), valid intervals above zero (AGT-010), template placeholder refused (AGT-011), Vendor (AGT-012); a site file with no devices now **fails** (AGT-005). Messages name the offending value and list the valid ones. `-PolicyOnly` skips the schema rules. | offline |
| `_AgentOnlyCommon.ps1` | `Test-AgentOnlyPreflight`, `Expand-AgentFromMsi`, `Invoke-AgentConfigValidator` | 3 | **The installer asks the Agent.** It extracts the MSI's files with `msiexec /a` (nothing is installed), runs `ATM360.Agent.exe --validate-config --config-file=<site file> --Agent:DataDirectory=<scratch>` (no hardware, no monitoring), and uses its verdict (exit 0 or 78) for the schema. The PowerShell mirror is used only if the Agent cannot give a verdict, and then it is reported as a WARN (`AGENT-CFG`, `AGENT-SRC`). Production policy rules (explicit AgentId, no secrets, HTTPS and a client certificate when the transport is on, no placeholders) always run. | offline with a stand-in Agent; Windows with the real Agent from the MSI |
| `_AtmCommon.ps1` | `Get-AgentDeviceClasses`, `Get-AgentVendorNames` | 3 | One list, also used by the lab guard (LAB-006), which previously held a wrong list. | offline: **the lists are compared with `Enums.cs`**, so they cannot drift |
| `Install-Atm360AgentOnly.ps1` | whole script | 2, 3, 6 | Stages: PREFLIGHT, MSI, CONFIG, SERVICE, HEALTH. Each failure names its stage. PREFLIGHT changes nothing and rolls nothing back. The site file is written **after** the MSI succeeds (a failed MSI never leaves a new configuration). Level 1 decides success; level 2 is reported. `-RehearseFailureAt` makes a stage fail on purpose so the rollback can be rehearsed on a spare ATM. | offline dry runs; Windows: fresh, upgrade, failure at every stage |
| `Rollback-Atm360AgentOnly.ps1` | whole script | 7 | Checks the previous MSI **before** changing anything; if it is missing or unreadable it stops with `ROLLBACK NOT POSSIBLE` and leaves the current version installed. Keeps the failed attempt's site file as `rollback\failed-appsettings.Local.<stamp>.json`. After a failed first install it removes the product, deletes a stale service registration with `sc.exe delete`, and fails loudly if the service or the product key is still there. After a restore it checks the version and level 1 and fails with `ROLLBACK FAILED` otherwise. Logs and the journal are never deleted. | Windows: rollback success, rollback refused for missing artifacts, first-install cleanup |
| `Verify-Atm360AgentOnly.ps1` | whole script | 9 | Two independent levels, below. Adds SVC-004 (service account is LocalSystem). The configuration check now uses the installed Agent's own validator. | offline (level 2 from heartbeat samples); Windows |
| `config/appsettings.*-LAB.json` | six templates | 4 | DN-LAB, NCR-LAB, HYOSUNG-LAB, GRG-LAB, OKI-LAB, GENERIC-LAB, on the real Agent schema. Transport off, remote operations off, no credentials, no thumbprint. Vendor behaviour comes from `Xfs:VendorOverride` and `Monitoring:Devices[].Vendor`. XFS DLL and registry discovery stay at the Agent defaults, which are configurable (`Xfs:DllPath`, `Xfs:AdditionalDllPaths`, `Xfs:RegistrySearchRoots`). **Only DN-LAB holds real logical names** (the five you listed). The other five hold `<FIELD-DISCOVERY: …>` placeholders, say `UNVERIFIED`, and the installer refuses them until someone fills them from `--discover-devices`. | offline |
| `Sign-AgentOnlyScripts.ps1`, `Test-AgentOnlyScriptSignatures.ps1` | new | 1 | See section 5. | Windows (`Test-AgentOnlySigning.ps1`); offline plan checks |
| `Build-AgentOnlyPackage.ps1` | `-SignScripts`, `-RequireSignedScripts` | 1 | Signs the staged scripts, **verifies**, then writes `SHA256SUMS.txt` and builds the MSI, in that order (a signature changes the file). Stages the templates and the verifier. An unsigned build prints a warning; `-RequireSignedScripts` refuses it. | offline (order of steps); Windows CI rehearsal checks the written hashes equal the signed files' hashes |

### 2.2 Agent (C#)

| Project | File | Member | Defect | Implementation | Tests |
|---|---|---|---|---|---|
| ATM.Agent.Hosting | `Composition.cs` | `ConfigFileFromArgs`, `BuildConfiguration` | 3 | `--config-file=PATH` replaces `%ProgramData%\ATM360\appsettings.Local.json` as the site file, so the installer can check a file before installing it. A missing file is an error (exit 78), not a silent default. | `ConfigFileValidationTests` |
| ATM.Agent.Hosting | `Program.cs` | `AgentProgram.RunAsync` | 3, 6 | Missing `--config-file` is exit 78; `InvalidDataException` (a file that is not JSON) is exit 78 instead of a crash. | `A_file_that_is_not_json_…`, `A_missing_config_file_…` |
| ATM.Agent.Hosting | `ConfigurationValidator.cs` | `ValidateMonitoring` | 5 | A device whose `AtmId` differs from the effective AgentId is an error: one agent monitors one ATM. | `A_device_that_names_a_different_ATM…` |
| ATM.Agent.Hosting | `Status.cs` | `AgentDiagnostics`, `AgentStatusProvider.BuildDiagnostics`, `ExplainHealth` | 4 | The heartbeat has a `Diagnostics` block: `AgentRunning`, `XfsManagerConnected`, `ConfiguredDevices`, `ConnectedDevices`, `PendingDevices`, `FailedDevices`, `FailedDeviceIds`, `LastSuccessfulStatusRead`, `RegisteredEventSubscriptions`, `LastEventReceived`, `HealthStatus`, `HealthReason`, `MonitoringLevel` (`NotConfigured`, `Starting`, `Operational`, `Partial`, `Failed`). Unknown has a stated reason and a transition rule (below). Nothing is inferred from the service running. | `HealthDiagnosticsTests`, `HostTests` (the real heartbeat file) |
| ATM.Agent.Hosting | `Health.cs` | `DevicesHealthCheck` | 5 | Devices not yet read successfully are Degraded, never Healthy. | `Devices_that_have_not_been_read_yet_are_not_healthy` |
| XFS.Contracts / XFS.Events / XFS.Core | `XfsEventStatistics`, `XfsManagerStatistics`, `XfsEventDispatcher`, `XfsManager` | 4 | Two read-only counters: the time of the last XFS event received, and how many device sessions have event registration. Optional trailing record parameters, so no caller changed. | `Statistics_report_when_the_last_event_arrived…` |

**When is `Health = Unknown` expected, and when does it end?** From process start until the first health evaluation completes, which is at most one `Agent:HealthCheckInterval` (30 s in the templates). After that it must be Healthy, Degraded or Unhealthy. `Diagnostics.HealthReason` says why. If it stays `Unknown` after a minute the health monitor is not running, which is a fault. Healthy needs every check to pass, including at least the devices being read.

### 2.3 Verification in two levels (`Verify-Atm360AgentOnly.ps1`)

- **Level 1, installation health:** layout, package hashes, configuration (the Agent's validator plus policy), service installed and running, **LocalSystem**, delayed start, recovery, fresh heartbeat. A heartbeat proves the process is alive, nothing more.
- **Level 2, hardware monitoring health** (read from `Diagnostics`): HW-001 XFS manager initialised, HW-002 devices connected, HW-003 last successful status read, HW-004 event subscriptions registered, HW-005 last event received, HW-006 journal operational, HW-007 the Agent's own health verdict. Each is PASS, WARN, FAIL or **UNKNOWN**; UNKNOWN is never turned into PASS.
- The installer succeeds on level 1 and prints level 2. Exit code of `Verify`: 0 level 1 passes; 1 level 1 fails; 2 level 1 passes but `-RequireHardware` was given and level 2 is not PASS.
- A level 2 PASS is the Agent's own claim. **It is not DN lab evidence.** The pilot test plan (P1 to P7) still decides hardware readiness.

### 2.4 LocalSystem XFS discovery (issue 8)

No change was made to discovery code: the read of `XfsPlatformOptions`, `XfsEnvironmentDiscovery` and the DN profile shows `C:\ProBase\bin\msxfs.dll` and `HKU\.DEFAULT\XFS` are already configurable candidates (`Xfs:AdditionalDllPaths`, `Xfs:RegistrySearchRoots`, `Xfs:DllPath`, `Xfs:VendorOverride`), not hard-coded in Agent business logic. What is new is the way to **see** whether discovery worked: `Diagnostics.XfsManagerConnected`, per-device `ConnectedDevices` and `FailedDeviceIds`, and level 2 HW-001 to HW-004 with hints that name the next place to look. Whether discovery works under LocalSystem on the DN200V is **not proved** and is the first thing the retest checks (section 7).

## 3. Rules the change keeps

Read-only monitoring; no `WFSExecute`; no financial code; no change to Fleet Management or Remote Operations; vendor behaviour stays in profiles (the templates only select a profile and list logical names); no secret, password or thumbprint in any template; the scripts never change an execution policy, never unblock a file and never bypass signing (a test scans the shipped scripts for `Set-ExecutionPolicy`, `Unblock-File`, `-ExecutionPolicy Bypass`, `Zone.Identifier`).

## 4. Test results, by bucket

| Bucket | Result | Evidence |
|---|---|---|
| **COMPILED** | The whole solution builds in the sandbox with .NET 10.0.100 on Linux (`EnableWindowsTargeting`): 0 warnings, 0 errors. | `dotnet build ATM360.sln` |
| **UNIT TESTED** | `ATM.Agent.Tests` 182 of 182 pass (new: `InstallerContractTests.cs`, a heartbeat assertion). `XFS.Core.Tests` 84 of 84. `XFS.Platform.Tests` 34 of 34. | `dotnet test`, sandbox |
| **UNIT TESTED (PowerShell 7.7, Linux)** | `Test-AgentInstallerOffline.ps1` 26 of 26. `Test-AgentOnlyPackage.ps1` 8 of 8. `Test-AtmPackage.ps1` 13 of 13. The preflight tests use a stand-in Agent; the Windows-only checks in that file (invalid path character, unsigned-script verification) are skipped on Linux. | `pwsh -File`, sandbox |
| **INSTALLER TESTED** | **Passed on the Windows CI runner** (run 49263498048, head `9316dbf`). Covers: `deploy/atm/windows-tests/Test-AgentOnlyInstaller.ps1` (MSI identity, corrupted and unreadable MSI, 1620 mapping, the Agent rejecting `CashInModule` from inside the MSI, tampered MSI refused, fresh install from a relative path with spaces and a different process directory, upgrade failure and rollback, upgrade, rollback refused when artifacts are missing, explicit rollback, downgrade refusal, failed first install at service start and after the MSI step, uninstall). Runs in the `agent-msi` job. | see CI result |
| **WINDOWS SERVICE TESTED** | **Passed on the CI runner** (same job, on a runner with no XFS). That job proves the service installs, runs as LocalSystem, writes a heartbeat with `Diagnostics`, and does **not** claim hardware health when there is none. | see CI result |
| **SIGNING TESTED** | **Passed on the CI runner** ("All signing tests passed"). Covers: `Test-AgentOnlySigning.ps1` (throwaway certificate; untrusted fails, wrong signer fails, tampering fails, trusted passes; signed package runs under `AllSigned` and under `RemoteSigned` with the downloaded-file mark, unsigned is blocked) and a release rehearsal build (`-SignScripts -RequireSignedScripts`) that checks the hashes were written after signing. | see CI result |
| **DN HARDWARE TESTED** | **Nothing.** No result in this report comes from the DN200V. | none |
| **NOT TESTED** | The `agent-release` workflow with a real certificate and the optional `signtool` MSI signing step (never run); a Windows PowerShell 5.1 run of the new tests outside CI; `-ExecutionPolicy AllSigned` on an ATM image with the enterprise trust store; 1618 retry; the MSI under application allow-listing. | |

**CI result:** `agent-msi` run 49263498048 on head `9316dbf`: offline installer tests, "All installer tests passed", "All signing tests passed" and the signed-release rehearsal all succeeded, and the `ci` run (.NET build and tests, deployment script tests) succeeded. This ran on a GitHub Windows runner with no XFS and no DN hardware. Nothing here is DN200V evidence. The CI builds `0.2.0-ci.10` (the new package) and `0.1.0-ci.10` (upgrade baseline); the earlier `0.1.0-ci.2` MSI is untouched.

## 5. Script signing and certificate trust

**Why:** unsigned scripts do not run under `AllSigned` and are blocked by `RemoteSigned` once downloaded (the `Zone.Identifier` mark). The fix is a signed package, not a lower policy.

**Build (release pipeline):**

```powershell
$env:ATM360_SIGNING_PFX_PASSWORD = '<from the pipeline secret store>'   # never a command-line argument, never in the repository
.\deploy\atm\Build-AgentOnlyPackage.ps1 -Version 0.2.0 -SignScripts -PfxPath .\signer.pfx `
    -TimestampServer http://timestamp.digicert.com -RequireSignedScripts
```

The order is fixed: stage the scripts, sign, verify, write `SHA256SUMS.txt`, build the MSI. `.github/workflows/agent-release.yml` does this from two repository secrets (`ATM360_SIGNING_PFX_BASE64`, `ATM360_SIGNING_PFX_PASSWORD`) and refuses to publish without them. **That workflow has not been run.** The CI rehearsal in `agent-msi.yml` does the same with a throwaway certificate.

**What the certificate must be:** a code-signing certificate (enhanced key usage 1.3.6.1.5.5.7.3.3) with a private key, SHA-256, not expired; sign with a timestamp so the signature outlives the certificate.

**What every ATM must trust** (done by Group Policy or your management tool, not by these scripts):
1. The signing certificate's issuing CA in `LocalMachine\Root` (or the enterprise CA store).
2. The signing certificate (public part) in `LocalMachine\TrustedPublisher`. Without it `AllSigned` asks "do you want to run software from this untrusted publisher?", which a non-interactive install cannot answer.

**Verify before you copy a package to an ATM, and on the ATM:**

```powershell
.\scripts\Test-AgentOnlyScriptSignatures.ps1 -Path .\scripts -ExpectedThumbprint <thumbprint of your signer>
```

Exit 0 means every script is intact (not changed after signing), chained to a trusted root and signed by that certificate. `-AllowUntrustedRoot` exists only for the CI test with a throwaway certificate: **never use it on an ATM.**

**What is not signed:** `ATM360.Agent.exe` and the MSI. Sign them with `signtool` in your pipeline (the release workflow has an optional, never-run step for the MSI). Unsigned CI builds (`0.x.0-ci.N`) are for machines where the security owner has approved running unsigned scripts.

## 6. Installing

Use absolute paths. The scripts now make them absolute, but a log you can read is easier with the real path.

```powershell
cd C:\ATM360\install
.\scripts\Test-AgentOnlyScriptSignatures.ps1 -Path .\scripts                 # signed package only
copy .\scripts\config\appsettings.DN-LAB.json C:\ATM360\install\DN200V-lab.appsettings.json   # edit AgentId
.\scripts\Install-Atm360AgentOnly.ps1 -MsiPath C:\ATM360\install\ATM360-agent-0.2.0-….msi `
    -ConfigPath C:\ATM360\install\DN200V-lab.appsettings.json -DryRun
.\scripts\Install-Atm360AgentOnly.ps1 -MsiPath C:\ATM360\install\ATM360-agent-0.2.0-….msi `
    -ConfigPath C:\ATM360\install\DN200V-lab.appsettings.json
.\scripts\Verify-Atm360AgentOnly.ps1
```

The first MSI built from this change is `0.2.0-ci.<run>`, newer than the field-tested `0.1.0-ci.2`, so it upgrades it. **Do not overwrite or delete the `0.1.0-ci.2` MSI or its `.sha256`.** To rehearse the rollback on a spare ATM: add `-RehearseFailureAt HealthCheck` to an upgrade.

For NCR, Hyosung, GRG and OKI: start from the `*-LAB` template, run `ATM360.Agent.exe --discover-devices` on that ATM, copy the logical names, delete devices the ATM does not have. Until then the installer refuses the file (AGT-011). Nobody has captured logical names for those vendors in this repository: the templates invent none.

## 7. DN200V retest checklist

Install nothing until step 1 and 2 pass. Record every deviation.

1. Download the `agent-msi` artifact of the pull request run. Check the MSI's SHA-256 against its `.sha256`.
2. If the package is signed: run the signature verifier; it must exit 0. If unsigned: get the security owner's written approval before running the scripts; do not unblock or change the policy on your own.
3. Copy `appsettings.DN-LAB.json`, set `AgentId`, run `Install-Atm360AgentOnly.ps1 -DryRun`. Expected: absolute paths printed, `AGENT-CFG` not shown (the dry run uses the PowerShell mirror), no failures.
4. Run the real install from the **relative** path that failed before (`.\ATM360-agent-….msi`) to see 1619 gone. Record the console output.
5. Expected at the end: level 1 PASS. Level 2 may be UNKNOWN for the first 30 to 60 seconds.
6. Wait one minute and run `Verify-Atm360AgentOnly.ps1`. Read level 2 line by line:
   - HW-001 PASS means WFSStartUp worked as LocalSystem (**first proof of issue 8**). FAIL: read the Agent log for the XFS discovery lines (DLL path, registry roots) and `ATM360.Agent.exe --discover-devices` run as LocalSystem (`psexec -s` or a scheduled task).
   - HW-002 should say 5 of 5 (IDC, CDM, CIM, PTR, SIU). Anything else: note which ones and the exact error from the log.
   - HW-004 PASS means events are registered. HW-005 stays UNKNOWN until something happens: open the safe door once.
   - HW-007 should read Healthy. If it is Degraded, `HealthReason` names why.
7. Compare with the earlier console run (4 of 4 devices): the LocalSystem service must see the same devices. A difference is the finding.
8. Run `Install-Atm360AgentOnly.ps1 -RehearseFailureAt HealthCheck` against a copy of the same version only on a spare ATM; check it returns to the previous version and keeps the failed attempt's site file.
9. Uninstall with `Uninstall-Atm360AgentOnly.ps1`; the data folder stays.
10. Then the pilot plan (`docs/xfs-platform/DN-LAB-PILOT-TEST-PLAN.md`, P1 to P7) decides readiness. **This report does not.**

## 8. Remaining issues

- Windows verification of everything in section 4 marked "not yet run". Until the `agent-msi` job is green on this change, the installer fixes are unproved on Windows.
- LocalSystem XFS discovery on the DN200V is unproved (issue 8).
- `ATM360.Agent.exe` and the MSI are not signed; the release workflow's MSI signing step has never run.
- Card reader media-word mapping, DN event decoders and the XFS manager restart recovery are separate open items from the readiness audit and were not touched here.
- The MSI's own `ProductName` check in `Test-MsiPackage` assumes `ATM360 Agent`; a renamed product would be refused until the default changes.
- `Verify` level 2 counts a device as connected from the Agent's own state. It does not read the device itself.
