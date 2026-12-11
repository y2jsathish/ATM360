# DN lab pilot readiness audit

Date: 2026-12-11. Scope: can ATM360 be installed on a DN200V lab ATM and run safely? Not a redesign. Branch audited: `main` at `608125d` (PR #77).

**Method and limits.** Everything below comes from reading the code and artifacts on `main`, the DN200V captures in `vendor-lab/DN`, and the GitHub Actions results for `main`. Nothing was compiled or run here: there is no .NET SDK, Windows, PowerShell or WiX in the audit environment. Where this audit disagrees with an earlier document (`FINAL-VERDICTS.md`, the 2026-12-11 field findings), the code on `main` wins and the difference is called out in section 1.

## 0. Verdict

**OVERALL LAB PILOT: NOT READY.** The design is safe for a lab pilot (read-only by construction, DN profile in place, DN200V run showed 4 of 4 devices connected and no dropped events), but five things stand between `main` and an ATM:

1. **`main` does not build.** CI has been red on every merge since PR #73. The Agent project fails to compile (CA1416) and one test project fails to compile. Nobody can produce an Agent or MSI from `main` today.
2. **The MSI has never been built**, is built by no CI job, and is unsigned. The one real run (console, prebuilt zip) is not the install path the pilot uses.
3. **Card reader: the false jam is fixed in code, but the three states (no card, inserted, removed) have no evidence in the repo**, and a real DN jam cannot be detected.
4. **Events: delivery works, meaning does not.** The Agent journals `raw_event_id` only. The class decoders are off, and the CDM table is wrong against what the DN200V actually sent (301 and 302 are the safe door, not cash unit events). No card insert/remove or printer open/close event has ever been captured.
5. **XFS manager restart is not handled at manager level** (sessions are rebuilt, `WFSStartUp` is never repeated), and **service mode (LocalSystem, session 0) has never been run on the DN200V**.

Shortest path: about 58 hours of engineering plus about 3.5 lab days (section 11).

## 1. Corrections to earlier documents

| Earlier statement | State on `main` |
|---|---|
| FINAL-VERDICTS and field findings 5.1: the Agent decodes an idle DN card reader as jammed with a full retain bin | **Already changed.** Commit `2b51738` (before the PR series) adds `CardReaderUsesVendorMediaCodes` to the DN profile and `StatusMapping.IdcMediaDn` and `RetainBinDn`, with a unit test. The 16:38 Agent run shows the card reader Online and Healthy with no jam. The remaining problem is evidence, not the mapping (section 2). |
| Field findings 6.1 to 6.3: version range, logical service source, library path need Agent changes | **Done in code.** `DieboldNixdorfProfile` has `OpenVersionAttempts` (swapped first), discovery reads `HKU\.DEFAULT`, the DLL path is found under `C:\ProBase\bin`, and `AgentComposition.DefaultAtmId` fixes the `CARD`/`CASH` AtmId. The 16:38 log confirms the manager loaded and 5 sessions opened. |
| FINAL-VERDICTS: "the Agent-only MSI PR may not exist" | **It exists and is merged** (PR #74, `a0545c7`): `Atm360Agent.wxs`, build, install, verify, rollback and uninstall scripts, offline tests. It has never been built (see section 4). |
| FINAL-VERDICTS: "main CI was red; fixed (#70 to #72, #75)" | **Main is red again.** Last green is `904b4ae` (PR #72). Red at `d9d38ad`, `4c2d56a` and `608125d`. PR #75 fixed CS1573 only. |

## 2. Phase 1: Card reader validation

**Verdict: PARTIAL. No idle false jam: PASS (code and unit test). No card / card inserted / card removed: FAIL (no evidence).**

### Current mapping (DN profile)

`DieboldNixdorfProfile.Capabilities` sets `CardReaderUsesVendorMediaCodes: true`. `CardReaderTranslator.Translate` then calls `StatusMapping.IdcMediaDn` and `StatusMapping.RetainBinDn`.

| Raw word | Standard XFS | DN mapping on `main` | Signal |
|---|---|---|---|
| media 0 | Present | Present (standard) | none |
| media 1 | NotPresent | NotPresent (standard) | none |
| media 2 | Jammed | **Present** | none (standard would raise `MediaJam`) |
| media other | per standard | per standard | `MediaJam` only if raw is 2, which is now mapped away |
| retain bin 2 | Full | **NotSupported** | none (standard would raise `RetainBinFull`) |
| retain bin 0, 1, 3, 4 | Ok, NotSupported, High, Missing | standard | High and Missing as standard |

### Required mapping

| State | Required Agent result | Today |
|---|---|---|
| No card | media NotPresent, no signals, reader Healthy | Correct if raw media is 1. Unproven (see below). |
| Card inserted | media Present, no signal, reader Healthy | Correct if raw media is 2. Unproven. |
| Card removed | back to NotPresent, no signal | Same. Unproven. |
| Real jam | `MediaJam` raised | **Not detectable.** The DN jam code was never observed, so nothing maps to Jammed. |

### Why this is not a PASS

1. The commit message of `2b51738` says "media 1 = no card, 2 = card in" was observed with a card in and out. **The raw captures are not in the repo.** `vendor-lab/DN/StatusCaptures` has no card-in or card-out export, `vendor-lab/DN/results.json` has 54 of 54 cases `NotRun`, and the Explorer baseline of 12:19:46 UTC shows `Media=Present` for **all three** IDC services at idle, including `DN_SecDipCardRdr_SAM1`. That may be right (a SAM slot can hold a permanent module) or may mean media word 2 is not "card in slot". The repo cannot tell.
2. Field findings 5.1 recorded raw media 2 on an idle reader. Either a card was resting in the dip slot at that time, or 2 means something else. This is the one open fact that decides the mapping.
3. The Agent does not journal a card-present change at all (media state is not a condition), so "inserted" and "removed" would not be visible in the Agent journal even with a perfect mapping. Evidence has to come from the Explorer export or from an IDC event.
4. The unit test builds its buffer from the same constants it checks (`TranslatorTests.Diebold_dip_reader_media_words_seen_on_the_DN200V`). It proves the logic, not the numbers.

### Files, classes and tests

| Item | Value |
|---|---|
| Files impacted | `src/Devices/ATM.Devices.Xfs/StatusMapping.cs`, `src/Xfs/XFS.Platform/Profiles/XfsVendorProfiles.cs`, `vendor-lab/DN/StatusCaptures/` (new evidence), `tests/ATM.Devices.Tests/TranslatorTests.cs` |
| Classes | `StatusMapping.IdcMediaDn`, `StatusMapping.RetainBinDn`, `CardReaderTranslator.Translate`, `DieboldNixdorfProfile` |
| Unit tests required | (a) replay the three real captures (raw bytes of no card, card in, card out, for `DN_SecDipCardRdr` and `DN_IDCS8700`) through `CardReaderTranslator.Translate` with the DN context and assert media and no `MediaJam` or `RetainBinFull`; (b) a SAM1 case; (c) when a real jam is produced in the lab, a test that the observed raw word raises `MediaJam`; (d) one regression test that a non-DN context still reads 2 as jammed (exists: `Other_vendors_still_read_media_2_as_jammed_and_retain_2_as_full`). |

## 3. Phase 2: Event validation

**Verdict: FAIL (decode and the card and printer events). Registration, delivery and logging: PASS in the field. Export: PARTIAL.**

| Check | Result | Evidence |
|---|---|---|
| WFSRegister | **PASS** | `Factories.cs` registers `System | Service | User` on every device (Execute is deliberately not registered, so PIN key events never arrive). The 16:38 run received 45 events with 0 dropped. |
| Event delivery | **PASS** | DN posts service events as WM_USER+21 and system events as WM_USER+23 to a top-level window (`XfsEventMessageMap.DieboldNixdorfObserved`, `ResilientMessagePump` with `requireTopLevel`). Safe door 301/1301 and 302/1302, dispenser 319/1318 and system event 4 reached the journal. |
| Event decode | **FAIL** | Only the system decoder is on. The journal carries `raw_event_id` and nothing else (`EventIngestor.OnNotification`; `NotificationTranslator.Translate` leaves `Detail` null). The class decoders are off by default (`Xfs:Events:ClassDecoders`), which is correct, because **the CDM table is wrong**: `CdmEventDecoder` labels 301 `Cdm.CashUnitThreshold` and 302 `Cdm.CashUnitInfoChanged`, while the DN200V sent 301 and 1301 when the safe door opened and 302 and 1302 when it closed. |
| Event logging | **PASS** | Daily JSON-lines journal, durable, `JournalFailures` 0, `PoisonEvents` 0. |
| Event export | **PARTIAL** | The journal files can be copied and the transport can ship them. `CanonicalEventLog` (JSON-lines replay format) exists but nothing in the Agent writes it. The Explorer has its own event export (`events.json`, `events.md`). |

### Required event support

| Event | Observed on the DN200V? | How the Agent surfaces it today | Verdict |
|---|---|---|---|
| Door open | Yes: CDM 301, CIM 1301 | Raw id in the journal; status refresh then raises condition `SafeOpen` (journal seq 21) | **PASS functionally** (via status refresh), no named event |
| Door close | Yes: CDM 302, CIM 1302 | Raw id; `SafeOpen` cleared (seq 47) | **PASS functionally** |
| Card insert | **No capture** | Nothing. The reader pushes no idle events (`CardReaderPushesIdleEvents: false`), media change is not a condition. | **FAIL** |
| Card remove | **No capture** | Nothing | **FAIL** |
| Printer open | **No capture**, and no PTR cover event or status field is decoded | Nothing | **FAIL** |
| Printer close | **No capture** | Nothing | **FAIL** |

Note: when the safe door opened, the CDM went Offline (OPEN_SWITCH, `StCode 24000CE5`) and the Agent reported the ATM `OutOfService` (`CriticalDeviceDown`) for about 15 seconds. That is the device's own report; decide with the DN specialist whether the pilot wants a door-open-in-service-mode to count as out of service.

## 4. Phase 3: Agent MSI build validation

**Verdict: FAIL (never built, unsigned, not in CI).**

| Item | Exists? | Notes |
|---|---|---|
| WiX project | Yes | `deploy/atm/installer/Atm360Agent.wxs` (WiX v4/v5): MajorUpgrade, service `ATM360Agent` (LocalSystem, demand start), data folder kept on uninstall, exclusive with the lab MSI. Never compiled. |
| Build script | Yes | `Build-AgentOnlyPackage.ps1` (publish win-x86 self-contained, stage, refuse lab content, hashes, `wix build`). Never run. |
| Upgrade script | Yes | `Install-Atm360AgentOnly.ps1` (same script upgrades; MSI is a major upgrade) |
| Rollback script | Yes | `Rollback-Atm360AgentOnly.ps1` (needs the previous MSI in `ProgramData\ATM360\installers\<version>`) |
| Signing configuration | **No** | Deliberate gap (`release.yml` line 32, `AGENT-ONLY-MSI.md` A3) |
| CI builds the MSI | **No** | `ci.yml` runs the offline PowerShell tests only. `release.yml` (tag only) does not build the Agent-only MSI (A1). |

### MSI build checklist
- [ ] `main` builds (section 11, item 1)
- [ ] Windows build agent with .NET 10 SDK and `dotnet tool install --global wix`
- [ ] `Build-AgentOnlyPackage.ps1` completes, produces `.msi`, `.sha256`, `SHA256SUMS.txt`
- [ ] Output has no Explorer, simulator, vendor-lab or sample data (the script enforces it)
- [ ] `ATM360.Agent.exe` is x86 and self-contained; record package size
- [ ] Sign executables and MSI, or record that the lab policy accepts unsigned

### Installation checklist
- [ ] Previous state captured (`rollback\agent-only-state.json`), configuration guard `AGT-001` to `AGT-006` passes
- [ ] `msiexec` returns 0, service registered, **not** started by the MSI
- [ ] `ATM360.Agent.exe --validate-config` passes; service delayed-auto with recovery 1, 5, 15 min
- [ ] `Verify-Atm360AgentOnly.ps1` exit 0: hashes, service, fresh `heartbeat.json` in state Running

### Upgrade checklist
- [ ] Install version N+1 over N with the same script; `ProgramData\ATM360` untouched
- [ ] Downgrade refused by Windows Installer
- [ ] Verify passes after upgrade

### Rollback checklist
- [ ] Force a failing verification; automatic rollback restores N and the old configuration
- [ ] Manual `Rollback-Atm360AgentOnly.ps1` with `-WhatIf` first
- [ ] Missing previous MSI is reported, not guessed
- [ ] Uninstall keeps data; `-RemoveData` removes it

## 5. Phase 4: Lab installation validation

**Verdict: FAIL (no installable package from `main`; scripts never run on a real ATM or on Windows PowerShell 5.1).**

| Operation | Artifact | Verified how | Status |
|---|---|---|---|
| Install | `Install-Atm360AgentOnly.ps1` | Offline script tests on PowerShell 7 in CI | Never run on an ATM |
| Start service | same script, `sc start` equivalent | none | Never run |
| Stop service | `ServiceControl Stop="both"` in the MSI | none | Never run |
| Upgrade | MajorUpgrade plus same script | none | Never run |
| Rollback | `Rollback-Atm360AgentOnly.ps1` | offline test | Never run |
| Uninstall | `Uninstall-Atm360AgentOnly.ps1` | offline test | Never run |

### Installation runbook (DN200V lab ATM)
1. Prerequisites: image Windows 10 21H2 (build 19044, as on the DN200V), ProBase running, local admin, a spare lab ATM or a maintenance window. Confirm .NET is not needed (self-contained).
2. Copy MSI, `.sha256` and a per-ATM configuration (`appsettings.AgentOnly.example.json`: `AgentId`, `Monitoring:Devices` from `ATM360.Agent.exe --discover-devices`, `Transport:Enabled=false` for the lab, `Xfs:DllPath=C:\ProBase\bin\msxfs.dll`). **Leave out the two PIN services (`DN_EPPV8`, `DN_PinRm4V`) for the first install**: their status read failed in the capability matrix and one is permanently Busy.
3. Run `.\Install-Atm360AgentOnly.ps1 -MsiPath <msi> -ConfigPath <config>` from an elevated Windows PowerShell 5.1 prompt.
4. Confirm `Verify-Atm360AgentOnly.ps1` exit 0 and the log line `XFS environment: ... vendor profile DN ... field verified true`.
5. Stop and start the service from `services.msc`; confirm `heartbeat.json` returns to Running.

### Verification checklist
- [ ] Service account is LocalSystem and the discovery finds the same logical names as the Administrator console run (`HKU\.DEFAULT`)
- [ ] The Agent sees events while running as a service (door open and close reach the journal)
- [ ] 5 sessions open (`Xfs.OpenSessions`), `CallsFailed` 0, `JournalFailures` 0
- [ ] ATM application unaffected (same transaction success, no new application errors)

### Known risks
| # | Risk | Likelihood | Impact |
|---|---|---|---|
| 1 | Service mode never run: window messages and `HKU\.DEFAULT` resolution under LocalSystem in session 0 | Medium | Critical: no events or no devices |
| 2 | MSI and WiX syntax never compiled | High | Blocks install |
| 3 | Scripts tested on PowerShell 7 only; ATMs ship Windows PowerShell 5.1 | Medium | Install script fails |
| 4 | Rollback never rehearsed | High | Stuck ATM |
| 5 | `Monitoring:Devices` is empty in the shipped `appsettings.json`; a wrong hand-written list monitors nothing | Medium | Silent no-op |
| 6 | Unsigned binaries blocked by lab policy or AV | Unknown | Blocks install |

## 6. Phase 5: 24-hour soak preparation

**Verdict: PARTIAL. Logging PASS. Telemetry PARTIAL. Memory and CPU metrics FAIL. Reconnect metrics PARTIAL.**

| Item | Finding |
|---|---|
| Logging | Serilog daily rolling file, 14 days, 50 MB cap per file, Windows Event Log for warnings and above (`Logging.cs`). The event source `ATM360 Agent` is created by the install script. PASS. |
| Telemetry | `heartbeat.json` (every 30 s) carries state, uptime, device link counts, event counters (received, published, dropped, queue depth, journal failures, poison), and XFS counters (open sessions, calls failed, watchdog trips). PASS for those. |
| Memory and CPU | **Not in the heartbeat.** `SelfHealingHost` reads `WorkingSet64`, but only when self-healing is on (off by default). `HostMonitor` samples whole-machine CPU and memory and is off by default; it does not give the Agent's own process. FAIL. Workaround for the lab: Performance Monitor counters on the `ATM360.Agent` process. |
| Reconnect metrics | Per-device link state (`Connecting`, `Connected`, `Recovering`, `Unreachable`) in the heartbeat and `LinkChanged` events in the journal, log lines "rebuilding session, attempt N". No cumulative reconnect counter. PARTIAL. |

### 24-hour soak execution plan
1. Prerequisite: service-mode install passes section 5 verification; ATM application running in its normal idle loop.
2. Start Performance Monitor logging at 1 minute for the `ATM360.Agent` process (Private Bytes, Working Set, % Processor Time, Handle Count, Thread Count) and the XFS manager host process; start 24 h.
3. Every 4 hours: record `heartbeat.json`, journal size, log size, count of `LinkChanged` and `ConditionRaised` per device.
4. At hour 6 and hour 18, open and close the safe door once and insert a card once (also feeds D3, D4).
5. At the end, export the journal, logs and perfmon file into `vendor-lab/DN/evidence/soak-<date>/`, then run `ATM360.VendorCertification` `validate` and `report`.

### Success criteria
- Agent state Running for 24 h, zero unplanned restarts
- Private Bytes growth under 10 percent between hour 1 and hour 24; handles and threads flat within 5 percent
- Average CPU under 2 percent of one core, no sustained peak over 10 percent
- `Dropped`, `JournalFailures`, `PoisonEvents`, `CallsFailed`, `WatchdogTrips` all 0
- Every link ends `Connected`; no device `Unreachable`; no false `MediaJam`, `RetainBinFull` or `MechanicalError`
- Disk use of logs and journal inside the configured caps

### Failure criteria
Any unplanned stop or restart; memory growth over 10 percent or monotonic growth; handle leak; any non-zero `WatchdogTrips` or `JournalFailures`; a device stuck in `Recovering` over 5 minutes; any false alert; any ATM application error attributable to the Agent.

### Required monitoring
Performance Monitor (process counters), `heartbeat.json`, the Agent log, the Windows Event Log (source `ATM360 Agent`), the ATM application log for the same period.

## 7. Phase 6: XFS manager restart test

**Verdict: FAIL.** Device sessions are rebuilt after errors, but the process-level XFS start-up is not.

| Scenario | Code path | Expected | Today |
|---|---|---|---|
| XFS service stop | `XfsServiceHungException` or fatal error, `RecoveryClassifier` returns `Recreate`, `DeviceSupervisor.RunAsync` closes and reopens the device | Links go `Recovering`, then `Unreachable` after the threshold; alerts raised | Plausible. Untested live. |
| XFS service start | Next loop iteration calls `WFSOpen` again with backoff | Links return `Connected`, `ConditionCleared` | **Likely fails.** `XfsManager.StartAsync` runs once (`_started`), so `WFSStartUp` and the application handle from before the stop are reused. |
| ProBase restart | Same, plus the message pump window and registrations | Same | Same risk; registrations are re-created by `WFSOpen` plus `RegisterAsync` only if the session is rebuilt |
| Temporary disconnect | `XfsTransientException` path: retry, then recreate after `FailuresBeforeRecovery` | Brief `Recovering`, then `Connected` | PASS by design (retry, then recreate after `FailuresBeforeRecovery`); not tested live |

### Recovery test plan (lab, GEN-004)
1. Baseline: all links Connected, heartbeat Running.
2. Stop the XFS manager service (operational permission, ATM out of service). Record: link states within 60 s, alerts, log lines.
3. Wait 2 minutes, start it. Record time until every link is Connected and events flow again (open and close the safe door to prove event delivery, not only status).
4. Repeat with a full ProBase restart and with a 10 second network-style disconnect (if a remote SP exists).
5. Pass: all links Connected within 5 minutes without restarting the Agent, and events delivered afterwards. If the Agent needs a restart, the test fails and the observed behavior is the evidence for the fix below.

### Required fixes
See I-10 (manager-level re-initialisation) and I-11. Interim mitigation for the first lab runs: let the service recovery action restart the Agent (exit the process when every device has been `Unreachable` for a configurable time).

## 8. Phase 7: 200 transaction observation test

**Verdict: PASS in code; no live evidence yet (counts as NOT READY in the final block until section 8 runs).**

| Check | Finding |
|---|---|
| No WFSExecute calls | `XfsSession.AsyncExecuteAsync` throws unless `XfsOptions.EnableExecute` is true, and `EnableExecute` is not bound from configuration (`ApplyXfs` in `Composition.cs`), so a settings file cannot enable it. The synchronous `WFSExecute` exists only in the native wrapper and is not reachable from the session API. No `Execute` call site exists in `Devices`, `Monitoring` or `Host`. |
| Read-only | Calls used: `WFSStartUp`, `WFSCreateAppHandle`, `WFSOpen`, `WFSRegister`, `WFSGetInfo` (class status and CDM cash unit info 303), `WFSFreeResult`, `WFSClose`, `WFSDeregister`, `WFSCleanUp`. The Explorer's own safety audit recorded the same set. |
| No device locking | No `WFSLock`, `WFSAsyncLock` or `WFSUnlock` in the code base. |
| No transaction impact | Design: `GetInfo` needs no lock; execute events are not registered. **Not proven**: a second application opening the same logical services and a 30 s status read of the card reader and dispenser while the ATM application transacts. The PIN services are the highest risk and are excluded from the first lab configuration. |

### Test plan
1. Run the ATM application's normal test script for 200 transactions (mix of withdrawal, balance, deposit if CIM present, receipt, card retain if the test cards allow) with the Agent running; then 200 without the Agent as a control.
2. Compare transaction success rate, average transaction time, ATM application error log count, device error counts.

### Monitoring checklist
- [ ] Agent heartbeat Running throughout, `CallsFailed` 0, `WatchdogTrips` 0
- [ ] ATM application log: no new XFS errors (open failures, lock conflicts, device busy) versus control
- [ ] Per-transaction timing within 2 percent of control
- [ ] Dispenser and card reader status correct after every transaction

### Acceptance criteria
200 of 200 transactions behave identically to the control run; zero ATM application errors attributable to ATM360; Agent journal shows no `ConditionRaised` that is not explained by a physical event.

## 9. Phase 8: DN certification minimum set

`vendor-lab/DN/results.json` has 54 of 54 cases `NotRun`; the Explorer export of 12:20 UTC shows 6 pass, 2 fail, 5 manual, 2 n/a but none of it is recorded as lab evidence. Minimum scope before the pilot (reusing existing case ids):

| Id | Scope | Pass criteria | Evidence required | Owner | Duration |
|---|---|---|---|---|---|
| D1 | Environment validation (`DN-GEN-001`, `002`, `003`, `007`) | Model, firmware, ProBase and ATM360 build recorded; vendor detected as DN; XFS constants compared with the SDK headers, zero unresolved differences; extras captured | Filled environment block (`vendor-lab/DN/Environment`), signed header comparison, `CertificationReport.json` | Lab lead and DN specialist | 0.5 day |
| D2 | Card reader (`DN-CR-001`, `002`, `006`; `003` if a jam can be produced safely) | No card, card in, card out produce NotPresent, Present, NotPresent with no `MediaJam` or `RetainBinFull`; jam raw code recorded | Raw exports of all three states for each IDC service, replay unit test, jam capture or an explicit waiver | Test lead | 0.5 day |
| D3 | Safe door and sensors (`DN-CD-008`, `DN-SI-001`, `002`, `003`, `004`) | Door open and close reflected by CDM (authority), CIM disagreement explained, tamper state matches the cabinet | Exports before, during, after; photo or note of the physical state | Test lead | 0.5 day |
| D4 | Events (new case, `DN-EV-001`) | Card insert and remove, door open and close, printer cover open and close each produce a named event and a journal entry with the verified id; class decoders enabled only for verified ids | Explorer event export, Agent journal, `CanonicalEventLog` capture as replay fixture, updated decoder tables with `VerifiedAgainstSpec = true` | CEN/XFS specialist | 1 day |
| D5 | Cash units (`DN-CD-001`, `002`, `003`, `005`, `007`) | The 7 cash units read by the Explorer match the other tool (counts, currency, status); low, empty, missing reflected | Cash unit capture beyond the first 4096 bytes (field findings 5.3), comparison table | Test lead | 0.5 day |
| D6 | 24-hour soak (`DN-GEN-005`) plus restart (`DN-GEN-004`) and 200 transactions (`DN-GEN-006`) | Section 6 success criteria; section 7 pass; section 8 acceptance | Perfmon file, heartbeat samples, journal, logs, ATM application logs | Release manager | 3 days elapsed (1 soak, 0.5 restart, 1 transactions, 0.5 review) |

Gate: D1 to D3 must pass before any install. D4 to D6 gate the 5-ATM, 14-day pilot, not the single lab ATM install.

## 10. Phase 9: Readiness dashboard

| Category | Status | Reason |
|---|---|---|
| Card reader | **PARTIALLY READY** | False jam fixed in code; three states unevidenced; real jam undetectable |
| Events | **NOT READY** | Delivery proven; decode wrong or off; card and printer events never captured |
| MSI | **NOT READY** | Never built; not in CI; unsigned; `main` does not build |
| Deployment | **NOT READY** | Scripts never run on Windows or an ATM; service mode untested |
| Soak test | **PARTIALLY READY** | Logging and heartbeat adequate; memory and CPU only via Performance Monitor; blocked by build |
| Recovery | **NOT READY** | No manager-level re-initialisation |
| Transactions | **PARTIALLY READY** | Read-only by construction and verified in code; 200 transaction test not run |
| Certification | **NOT READY** | 0 of 54 cases recorded; environment block empty |

## 11. Issue table and shortest path

Severity: Critical blocks the first install, Major blocks a certification step or the soak, Minor does not block. Hours are engineering effort excluding lab time.

| Id | Phase | Project | File | Class | Method | Sev. | Fix | Hours |
|---|---|---|---|---|---|---|---|---|
| I-01 | 3, 4 | ATM.Agent.Hosting | `src/Host/ATM.Agent.Hosting/Composition.cs` (line 154) | `AgentComposition` | `AddAtm360Agent` | **Critical** | CA1416: the `[SupportedOSPlatform]` lambda is not accepted. Create the Win32 pump from a small `[SupportedOSPlatform("windows")]` helper called inside the `OperatingSystem.IsWindows()` branch, or a justified `#pragma warning disable CA1416`. | 1 |
| I-02 | 3 | XFS.Core.Tests | `tests/XFS.Core.Tests/EventDecoderTests.cs` (line 110) | `EventDecoderTests` | `Decode` and `Class_decoders_are_off_until_registered` | **Critical** | CS0246: add `using Atm360.Xfs;` (for `XfsResultView`, `XfsServiceClass`, `XfsEventClass`). | 0.25 |
| I-03 | 3 | whole solution | `ATM360.sln` | n/a | n/a | **Critical** | The four compile errors stop the build at two projects, so projects that depend on them were not compiled. Expect more errors after I-01 and I-02; budget for them and confirm CI is green before anything else. | 3 |
| I-04 | 1 | ATM.Devices.Xfs | `src/Devices/ATM.Devices.Xfs/StatusMapping.cs` | `StatusMapping` | `IdcMediaDn`, `RetainBinDn` | **Critical** (evidence) | Capture no card, card in, card out on all three IDC services; commit the raw bytes; add replay tests; confirm 1 and 2 and the SAM1 reading. Change nothing if the evidence agrees. | 4 (1 lab) |
| I-05 | 1 | ATM.Devices.Xfs | same | `StatusMapping` | `IdcMediaDn` | Major | Map the DN jam raw code once observed (lab jam or DN specialist), with a test. Until then jam detection is off for DN readers and `DN-CR-003` cannot pass. | 3 |
| I-06 | 2 | XFS.Events | `src/Xfs/XFS.Events/Decoding/StandardDecoders.cs` | `CdmEventDecoder` (and `IdcEventDecoder`, `PtrEventDecoder`) | constructors (`Add` table) | Major | Correct CDM 301 and 302 to safe door open and closed (CIM 1301 and 1302), 319 and 1318 to what the capture shows; verify IDC and PTR ids against a capture and the header; set `VerifiedAgainstSpec` per entry; keep `ClassDecoders=false` until done. | 6 |
| I-07 | 2 | ATM.EventProcessing.Core | `src/Events/ATM.EventProcessing.Core/Ingestion.cs`, `Model.cs`, `Options.cs` | `EventClassifier`, `EventTypes`, `EventProcessingOptions.Catalog` | `Classify` | Major | Add named types for door open and close, card inserted and removed, printer cover; ship a DN catalog (or profile-supplied entries) for the verified ids. Confirm `Catalog` binds from `appsettings.json` (the property is get-only with required members; no test binds it from configuration today). | 6 |
| I-08 | 2 | ATM.Devices.Xfs | `src/Devices/ATM.Devices.Xfs/NotificationTranslator.cs` | `NotificationTranslator` | `Translate` | Major | Put the canonical payload name and fields into `DeviceNotification.Detail` (EVENT-FRAMEWORK E2) so the journal says what happened. Keep PIN key data out. | 4 |
| I-09 | 2 | ATM.Agent.Hosting / XFS.Events | `Composition.cs`, `CanonicalEvents.cs` | `AgentComposition`, `CanonicalEventLog` | `AddAtm360Agent` | Minor | Optional config switch that writes a `CanonicalEventLog` capture for replay fixtures. For the lab use the Explorer export (it already records payload hex) and skip this. | 6 (optional) |
| I-10 | 6 | XFS.Core | `src/Xfs/XFS.Core/XfsManager.cs` | `XfsManager` | `StartAsync` (idempotent, no restart) | **Major** | Add manager re-initialisation: after the supervisor's repeated `Recreate` failures, run `WFSCleanUp`, `WFSStartUp`, `WFSCreateAppHandle` and re-open sessions. Unit test with the fake native API. Interim: exit the process when all devices stay `Unreachable` so service recovery restarts it. | 12 (interim 4) |
| I-11 | 5 | ATM.Agent.Hosting | `src/Host/ATM.Agent.Hosting/Status.cs` | `AgentStatusProvider`, `AgentStatus` | `GetStatus` | Major | Add process working set, private bytes, CPU time, handle and thread counts and a cumulative reconnect counter to the heartbeat. Lab can use Performance Monitor instead, so this is not a gate. | 4 |
| I-12 | 4, 6 | ATM360.Agent | `src/Host/ATM360.Agent/Program.cs` | n/a | service start | **Critical** | Run the Agent once as the installed LocalSystem service on the DN200V: logical services found, events delivered, journal written. No code change expected; this is a lab test with a 1 hour budget. | 2 |
| I-13 | 3 | deploy / CI | `.github/workflows/ci.yml`, `deploy/atm/Build-AgentOnlyPackage.ps1`, `deploy/atm/installer/Atm360Agent.wxs` | n/a | n/a | **Critical** | Add a Windows CI job that runs `Build-AgentOnlyPackage.ps1` and uploads the MSI; fix whatever WiX or publish errors appear (AGENT-ONLY-MSI A2). | 8 |
| I-14 | 4 | deploy/atm | `deploy/atm/*AgentOnly*.ps1`, `tests/Test-AgentOnlyPackage.ps1` | n/a | n/a | Major | Run the offline tests under Windows PowerShell 5.1 as well as 7 in CI. | 2 |
| I-15 | 4 | deploy/atm | `Install-Atm360AgentOnly.ps1`, `Rollback-Atm360AgentOnly.ps1` | n/a | n/a | Major | Rehearse install, upgrade, rollback, uninstall on a spare image or the lab ATM (AGENT-ONLY-MSI A5). Fix findings. | 12 |
| I-16 | 3 | pipelines | `.github/workflows/release.yml` | n/a | n/a | Minor (lab) | Signing step; not needed if the lab accepts unsigned packages. Record the decision. | 4 |
| I-17 | 4 | ATM360.Agent | `src/Host/ATM360.Agent/appsettings.json` | n/a | n/a | Minor | `Monitoring:Devices` is empty. Hand-write from `--discover-devices`, excluding the PIN services at first; A4 automates this later. | 1 |
| I-18 | 8 | vendor-lab | `vendor-lab/DN/results.json`, `Environment/environment.md` | n/a | n/a | Major | Enter the Explorer results and the missing environment values (model, firmware, ProBase, build); re-run `validate`. | 3 |
| I-19 | 8 | docs | `docs/xfs-platform/FINAL-VERDICTS.md`, `vendor-lab/DN/Mappings/FIELD-FINDINGS-DN200V-2026-12-11.md` | n/a | n/a | Minor | Mark the stale statements listed in section 1. | 1 |
| I-20 | 7 | ATM.Agent.Hosting | `Composition.cs` (`ApplyMonitoring`), discovery | `DeviceDiscoveryReport` | `ClassFor` | Minor | `--discover-devices` offers `PIN`. Add a note or a switch so the first lab config leaves PIN services out; confirm in the lab that opening `DN_EPPV8` is harmless before including it. | 1 |
| I-21 | 2 | ATM.EventProcessing.Core | `Ingestion.cs` | `MonitoringEventSource` | atm-level events | Minor | `AtmStateChanged` events carry `Vendor: Unknown` and a startup `AgentHealthChanged` Warning ("XFS manager has not started") on every start. Cosmetic; fix when touching the area. | 1 |

### Shortest path to READY FOR DN LAB PILOT

| Step | Items | Hours | Lab days |
|---|---|---|---|
| 1. Make `main` build and keep CI green | I-01, I-02, I-03 | 4.25 | 0 |
| 2. Produce an MSI in CI, then rehearse it | I-13, I-14, I-15, I-17 | 23 | 0.5 |
| 3. Card reader evidence, then fix only what the evidence shows | I-04, I-05 | 7 | 0.5 |
| 4. Service-mode run and D1 to D3 | I-12, I-18, I-19, I-20 | 7 | 1 |
| 5. Event ids and names (D4) | I-06, I-07, I-08 | 16 | 1 |
| 6. Restart handling (interim, then real) | I-10 | 4 to 12 | 0.5 |
| 7. Soak, restart and 200 transactions (D5, D6) | I-11 (optional) | 4 | 3 |
| Total | | about 58 | about 3.5 on the critical path, 6.5 with D5 and D6 |

Order matters: step 1 first (nothing else can be verified), then 2 and 3 in parallel, then 4. The lab ATM can take the Agent after step 4 (observation only, short sessions). The soak, restart and transaction tests (step 7) should run only after steps 5 and 6.

## 12. Phase 10: GO / NO-GO

```
DN CARD READER            NOT READY
DN EVENTS                 NOT READY
AGENT MSI                 NOT READY
LAB INSTALLATION          NOT READY
SOAK TEST READINESS       NOT READY
XFS RESTART READINESS     NOT READY
TRANSACTION SAFETY        NOT READY
CERTIFICATION READINESS   NOT READY

OVERALL LAB PILOT         NOT READY
```

A category becomes READY only with evidence: for the card reader, the three raw captures and a replay test; for events, a verified event table and a journal that names door, card and printer events; for the MSI, a built, installed, upgraded and rolled back package; for installation, a service-mode run on the DN200V; for soak, a 24 hour run meeting section 6; for restart, a passed section 7 test; for transactions, the 200 transaction comparison; for certification, D1 to D6 recorded in `results.json`.

Transaction safety is the category closest to READY: the code review found no execute, lock or write path, and only the live comparison is missing.
