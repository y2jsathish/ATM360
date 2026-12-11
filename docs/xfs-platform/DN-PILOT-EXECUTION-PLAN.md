# DN lab pilot: execution plan for the remaining blockers

Date: 2026-12-11. Follows `DN-LAB-PILOT-READINESS-AUDIT.md`. DN200V only. Scope: the gaps still open after the compile fix (PR #79, CI green) and the already-fixed discovery, version negotiation and false-jam work. Items I-01 to I-03 are closed and not repeated.

**Limits.** Nothing here was run on a DN200V, and nothing was compiled locally. The one new piece of automation, `.github/workflows/agent-msi.yml`, runs on the pull request that adds it; its result is stated in section 3. Spec numbers (event ids, field order) are never taken from memory in this plan: where a value is not in a DN capture it is marked **to verify against the header** and the procedure says how.

## 0. Summary of verdicts

| Area | Verdict | One-line reason |
|---|---|---|
| DN card reader | **NOT READY** | The repo's own captures contradict the label the DN mapping gives raw media 2 (section 1) |
| DN events | **NOT READY** | Door open and close are verified by capture; card and printer have no event evidence; class decoders unverified |
| Agent MSI | **PARTIALLY READY** | **Built in CI** (run 48822566547): the first build failed with WIX0230 (data folder component needed an explicit GUID, fixed); then build, install, upgrade, downgrade refusal and uninstall all passed on a Windows runner. Not yet installed on a DN200V, not signed |
| Lab installation | **NOT READY** | Nothing rehearsed on an ATM or on Windows PowerShell 5.1 outside CI |
| Service mode | **NOT READY** | Never run as LocalSystem on the DN200V |
| XFS restart | **NOT READY** | Manager is started once and never re-initialised |
| Soak test | **PARTIALLY READY** | Procedure and PerfMon cover the telemetry gap; blocked by install and service mode |
| Transaction safety | **PARTIALLY READY** | Read-only proven in code; no live run |
| Certification | **NOT READY** | 54 of 54 cases NotRun; environment block empty |
| **Overall DN pilot** | **NOT READY** | Critical path in section 10: about 48 engineering hours and about 6 lab days |

## 1. Workstream 1: card reader evidence validation

### 1.1 What the repo already proves (new finding)

The audit said the three card states were unevidenced. That was too weak: `vendor-lab/DN/Environment/CompatibilityReport.md` and `EventCaptures/events.json` hold a real card sequence from 12:20:35 to 12:20:40 UTC, and it **does not agree with the commit message of `2b51738`**.

Leading raw words of the IDC status (device, media, retain bin, security, cards, chip power) for `DN_SecDipCardRdr`:

| Time (UTC) | Raw words | Explorer decode (DN mapping on main) | vendor extra `115000` / `115009` |
|---|---|---|---|
| 12:19:46 (baseline) | 0 **2** 2 1 0 5 | Media **Present** | 0 / 0 |
| 12:20:35 | 0 **6** 2 1 0 5 | Latched | 2 / 1 |
| 12:20:37 | 0 **1** 2 1 0 7 | NotPresent | 1 / 3 |
| 12:20:39 | 0 **6** 2 1 0 5 | Latched | 2 / 1 |
| 12:20:40 | 0 **2** 2 1 0 5 | Present | 0 / 0 |

`DN_SecDipCardRdr_SAM1` reads media 2 in every row (chip power 3), and `DN_IDCS8700` reads media 2 at idle (chip power 6). The two vendor extras on the reader and on SAM1 move together with the media word.

What this means:

1. **Raw media 2 is the idle value on all three readers**, including the SAM slot, which cannot hold a card, and the sequence ends back on 2. The commit message says 1 means no card and 2 means card in the slot. The capture says otherwise (hypothesis H-B below).
2. The DN mapping on main turns that idle 2 into `MediaState.Present`. **No alert results** (no signal depends on Present), so this is not a pilot safety defect, but any display or rule that reads `Media` would call an empty reader "card present".
3. The sequence 2, 6, 1, 6, 2 is consistent with an insert, a removal, a second insert and a removal, but nobody recorded what was done between reads, so the repo cannot say which raw value is "card in the slot". That is why this is **NOT READY**, not "fixed".

| Hypothesis | Raw 2 | Raw 6 | Raw 1 | Supported by |
|---|---|---|---|---|
| H-A (commit `2b51738`, main today) | card in slot | latched (standard) | no card | the commit message only; no capture in the repo |
| H-B (this capture) | idle, no card | card inserted or latched | transient, card leaving or not present | idle on three readers incl. SAM; end state is 2; extras 0 at idle |

### 1.2 Evidence collection procedure (about 0.5 day, DN200V, Explorer 1.0.0)

Pre-conditions: ATM out of service, ATM application stopped or idle, Explorer only (do not run the Agent at the same time), one test card, a second person with a stopwatch to call out states.

1. Start the Explorer, open `DN_SecDipCardRdr`, `DN_SecDipCardRdr_SAM1`, `DN_IDCS8700`, start Watch at 500 ms, start the event monitor with all event classes.
2. Call and record every step with a wall-clock time (write it in `Environment/card-capture-log.md`): "T+0 no card, hands off", "T+10 card at the slot, not inserted", "T+20 card half inserted", "T+30 card fully inserted and held", "T+45 card pulled out halfway", "T+55 card removed", "T+65 no card, idle". Hold each state at least 10 seconds.
3. Repeat the whole cycle 3 times, then repeat once with the card inserted the wrong way round (magnetic stripe up) and once with a removed card left in the slot's mouth.
4. For each cycle export raw status bytes (first 64 bytes of each status read), the vendor extras string, and the event list. Export once at the end.
5. If a jam can be produced safely with a damaged test card, do it once with DN specialist supervision and record the raw word. Otherwise record "jam not produced" as a waiver (see `DN-CR-003`).

### 1.3 Capture checklist

- [ ] Time-stamped physical-state log with at least 3 cycles and the wrong-way and half-inserted cases
- [ ] For each of the three IDC services: raw first 64 bytes per read (not only the decoded text)
- [ ] `lpszExtra` string per read (keys `115000` and `115009` and any others)
- [ ] Event list for the same window (to settle whether the reader ever pushes an event)
- [ ] Explorer logs and the safety audit (no execute, no blocked call)
- [ ] Machine id masked as `ADB0XXXX`; no real card data (use a test card; the reader is read-only so no track data is read)

### 1.4 Required raw exports and repository updates

| Path | Content |
|---|---|
| `vendor-lab/DN/StatusCaptures/idc-cycle-<n>-raw.json` | per read: UTC time, service, hex of the first 64 bytes, extra string |
| `vendor-lab/DN/StatusCaptures/card-capture-log.md` | the physical-state log with times |
| `vendor-lab/DN/EventCaptures/idc-events.json` | Explorer event export for the window |
| `vendor-lab/DN/evidence/` via `add-evidence` | `ATM360.VendorCertification add-evidence --root vendor-lab --vendor DN --case DN-CR-002 --kind DeviceSnapshot --file <path>` for each file, so the SHA-256 is recorded in `results.json` |
| `tests/ATM.Devices.Tests/Fixtures/dn200v/idc-*.json` | the same reads as test fixtures (see 1.5) |

### 1.5 Replay test implementation

Fixture shape (one object per read; the expected state is the lab lead's annotation, not the Agent's output):

```json
{ "service": "DN_SecDipCardRdr", "utc": "2026-12-11T12:20:35.317Z", "physical": "card inserted and held",
  "hex": "00 00 06 00 02 00 01 00 00 00 05 00", "expectMedia": "CardInSlot", "expectNoSignals": true }
```

Test (xUnit, in `TranslatorTests.cs` or a new `DnReplayTests.cs`):

```csharp
public static IEnumerable<object[]> DnIdcReads() =>
    DnFixtures.Load("idc-*.json").Select(f => new object[] { f });

[Theory, MemberData(nameof(DnIdcReads))]
public void Replayed_DN200V_card_reader_reads_decode_as_the_lab_annotated_state(DnIdcFixture f)
{
    using var w = new Wire();
    var s = CardReaderTranslator.Translate(View(w, f.AsPayload()), DnCtx);   // AsPayload: bytes from Hex, then a null extra pointer
    Assert.Equal(f.ExpectMedia, s.Media);
    Assert.False(s.Has(DeviceSignal.MediaJam));
    Assert.False(s.Has(DeviceSignal.RetainBinFull));
    Assert.Empty(s.Signals);
}

[Fact]
public void Every_idle_read_in_the_captures_is_an_idle_state_on_all_three_readers() { /* all fixtures with physical == "idle" must decode to the same Media */ }
```

`DnFixtures`, `DnIdcFixture.AsPayload` and `Wire` already exist or are 20 lines each; the fixtures make the test fail if anyone changes the mapping against the evidence. Keep the existing `Other_vendors_still_read_media_2_as_jammed_and_retain_2_as_full`.

### 1.6 Required unit tests (after the capture)

1. Replay theory above (all reads, all three services).
2. Idle equality across `DN_SecDipCardRdr`, `DN_SecDipCardRdr_SAM1` and `DN_IDCS8700`.
3. The `IdcMediaDn` table test: every raw value seen in the capture has an asserted state.
4. Retain bin: raw 2 on a reader with no retain bin never raises `RetainBinFull` (exists; keep).
5. If a jam is produced: its raw word raises `MediaJam` for DN (new).
6. Decision for the vendor extras `115000` and `115009`: if they carry the card position unambiguously, read them in `VendorExtras` for DN and add a test; otherwise leave as extras.

### 1.7 Likely code change (not made here; needs your go-ahead)

If the annotated capture confirms H-B: `StatusMapping.IdcMediaDn` maps raw 2 to `NotPresent` instead of `Present`, raw 6 stays Latched, raw 1 stays NotPresent, plus the tests above. It is a one-line change in `src/Devices/ATM.Devices.Xfs/StatusMapping.cs` and changes only what `Media` displays, not any alert. **Do not make it before the capture**: the same unproven premise produced the current mapping.

**Output: NOT READY.** Remaining work: 1.2 to 1.6 (about 6 hours of engineering and 0.5 lab day). Files: `StatusMapping.cs` (`IdcMediaDn`), `XfsVendorProfiles.cs` (`DieboldNixdorfProfile.Capabilities`), `TranslatorTests.cs`, the fixtures.

## 2. Workstream 2: event validation and decoding

### 2.1 What the captures verify

| Event | Capture evidence | Status |
|---|---|---|
| CDM 301 and CIM 1301 (Service class, no payload) | Seen at 12:19:50, safe door opened; Agent journal seq 19 and 20 then `SafeOpen` condition (seq 21) | **Verified by capture** as "safe door opened" |
| CDM 302 and CIM 1302 (no payload) | 12:20:12, safe door closed; journal seq 38 and 39 | **Verified by capture** as "safe door closed" |
| CDM 319 and CIM 1318 (about 1 KB payload, cash unit records) | Seen with the dispenser pulled and pushed; journal seq 30, 31, 40, 41 | Observed. Name and payload layout **to verify against the header** |
| System 4 | `WFS_SYSE_DEVICE_STATUS`, decoded by the Explorer as state Offline for physical device `DN_CrsRm4V` | **Verified by capture** and decoded by `SystemEventDecoder` |
| IDC (any) | None. Explorer registered all event classes; the 12:20:35 to 12:20:40 card sequence produced status changes only, no IDC event | **No IDC event is generated for a card insert or removal when nothing is pending** (consistent with `CardReaderPushesIdleEvents: false`) |
| PTR cover (printer open, close) | No capture | Unknown |

**Consequence for Card Insert and Card Remove.** A passive, read-only monitor cannot get these as events: the dip reader reports a card to an application only while that application has a read command outstanding, and ATM360 never issues one (execute is disabled by design). So they can only come from the status transition, which makes them a derived event that depends entirely on workstream 1. This is a design fact, not a defect; the pilot should say so in the certification case (waiver for "event", pass for "status transition within the poll or refresh time").

### 2.2 Current tables versus the evidence

| File | Class | Entry | Problem |
|---|---|---|---|
| `src/Xfs/XFS.Events/Decoding/StandardDecoders.cs` | `CdmEventDecoder` | 301 `Cdm.CashUnitThreshold` (User), 302 `Cdm.CashUnitInfoChanged` | **Wrong for DN**: 301 and 302 are safe door open and closed, as Service events with no payload |
| same | `CdmEventDecoder` | 303 to 308 | Unverified; 319 not present |
| same | `IdcEventDecoder` | 201 to 208 | Unverified; never observed |
| same | `PtrEventDecoder`, `PinEventDecoder`, `SiuEventDecoder` | all | Unverified; never observed |

### 2.3 Correct decoder tables (to apply after each id is verified)

Only entries with capture evidence are written now; every other id stays out of the enabled set until a header check and a capture exist.

```csharp
public sealed class DnCdmEventDecoder : TableEventDecoder
{
    public DnCdmEventDecoder() : base(XfsServiceClass.Cdm)
    {
        AddVerified(XfsEventClass.Service, 301, "Cdm.SafeDoorOpened", capture: "vendor-lab/DN/EventCaptures/events.json#12:19:50");
        AddVerified(XfsEventClass.Service, 302, "Cdm.SafeDoorClosed", capture: "vendor-lab/DN/EventCaptures/events.json#12:20:12");
        Add(XfsEventClass.Service, 319, "Cdm.CashUnitInfoChanged", verified: false);   // name per header; payload is cash unit records
    }
}
public sealed class DnCimEventDecoder : TableEventDecoder   // class number 13, ids 13xx
{
    public DnCimEventDecoder() : base(XfsServiceClass.Cim)
    {
        AddVerified(XfsEventClass.Service, 1301, "Cim.SafeDoorOpened", capture: "...#12:19:50");
        AddVerified(XfsEventClass.Service, 1302, "Cim.SafeDoorClosed", capture: "...#12:20:12");
    }
}
```

Where the standard table and the DN capture disagree (CDM 301 and 302), the **DN decoder wins and is registered by the DN profile, not globally**. Today `Xfs:Events:ClassDecoders` is one global switch for all vendors; the id numbering is vendor-specific in practice, so the decoder set must come from the profile (`IXfsVendorProfile` gets an `EventDecoders` list; the generic profile returns the standard set). This is the only structural change and it is small.

### 2.4 Configuration updates

```json
"Xfs": { "Events": { "ClassDecoders": false, "DnVerifiedDecoders": true } },
"EventProcessing": {
  "Catalog": [
    { "EventClass": "Service", "RawEventId": 301, "DeviceClass": "CashDispenser", "EventType": "SafeDoorOpened",  "Severity": "Warning" },
    { "EventClass": "Service", "RawEventId": 302, "DeviceClass": "CashDispenser", "EventType": "SafeDoorClosed",  "Severity": "Info" }
  ]
}
```

Before relying on `Catalog` from `appsettings.json`: add a binding test. `EventProcessingOptions.Catalog` is a get-only list of types with `required` members, and no test binds it from configuration today (audit I-07).

### 2.5 Event capture for the missing ones (about 0.5 day)

1. Safe door: repeat open and close three times (adds repeatability evidence).
2. Printer: open and close the receipt printer cover three times with the Explorer watching `DN_PtrRcpt`, `DN_SystemCtrlInt` and the event monitor. Record: PTR raw status and extras, SIU sensors and doors, any event. Expected outcomes, none assumed: a PTR event, a PTR status or extra change, a SIU change, or nothing. If nothing changes, record "not observable by ATM360" and waive.
3. Cash unit pull and push: keep 319 and 1318 and capture the full payload (the existing export is truncated at 1024 bytes; use the Explorer's memory probe export).
4. Card: see 1.2; additionally record whether any event appears.

### 2.6 Replay fixtures

`tests/XFS.Core.Tests/Fixtures/dn200v/events-*.jsonl` in `CanonicalEventLog` form, built from the Explorer export (it already carries `EventId`, `ServiceHandle`, `Hex`). Tests: (a) 301 and 302 decode to the DN names with `DnVerifiedDecoders=true`, (b) the same ids decode as Unknown with it off, (c) 319 stays Unknown or unverified until the header check, (d) every fixture replays through `EventClassifier` to the expected `EventType`, (e) `StandardEventDecoders.Unverified()` is empty for every decoder the DN profile registers.

### 2.7 What must be true before `ClassDecoders=true`

1. Every entry the profile registers has `VerifiedAgainstSpec = true` **and** a capture reference (path and timestamp) in the table, or it is not registered.
2. Ids checked against the DN xfs headers (D1 `DN-GEN-001`), recorded with the header version.
3. Replay fixtures green in CI for each registered entry.
4. The decoder set is chosen by the vendor profile (2.3), so enabling it on a DN machine cannot affect any other vendor.
5. Certification rule E4 (EVENT-FRAMEWORK-COMPLETE): a profile that enables class decoders while `Unverified()` is non-empty fails `ATM360.VendorCertification validate`.
6. `NotificationTranslator.Translate` (audit I-08) writes the canonical name and fields into `Detail`, otherwise the journal still shows only `raw_event_id`. PIN key digits stay out (the allowed-attribute and denied-fragment rules already drop `key`, `pin`, `track`, `card`).
7. A 24-hour soak with it on shows zero poison events.

For the first 1-ATM pilot the minimum is items 1, 3, 4 and 6 for the door entries only, with the generic `ClassDecoders` flag left false.

**Output: NOT READY.** Remaining: `StandardDecoders.cs` (`CdmEventDecoder` ctor), new `DnCdmEventDecoder` and `DnCimEventDecoder`, `IXfsVendorProfile` and `DieboldNixdorfProfile` (decoder list), `Composition.cs` (`AddAtm360Agent`, decoder registration), `NotificationTranslator.Translate`, `EventClassifier.Classify` and `EventTypes`, fixtures and tests. About 14 hours and 0.5 lab day.

## 3. Workstream 3: Agent MSI production build

### 3.1 Can an MSI be produced today?

**Yes (update after the first CI runs).** The `agent-msi` job's first run failed with `WIX0230` on the data folder component (a component whose only content is `CreateFolder` needs an explicit GUID); the fix is merged and the next run passed every step, including the install, upgrade, downgrade refusal and uninstall rehearsal on the runner. What follows is the original read-through, kept for the record.

**Original assessment: probably yes, but nobody had done it.** `main` builds (CI green on `d4b7770`), `Build-AgentOnlyPackage.ps1` and `Atm360Agent.wxs` are complete on paper, and `windows-latest` has everything needed. Read-through of the WiX source found no construct that is invalid in WiX v4 or v5 (`Package` with `MajorUpgrade`, `Files` with `Exclude`, `StandardDirectory`, `Launch`, `ServiceInstall` and `ServiceControl` in one component). The only way to know is to run it, so:

**CI addition (in this PR): `.github/workflows/agent-msi.yml`.** On Windows it:
1. installs WiX 5.0.2 and .NET 10;
2. runs `Test-AgentOnlyPackage.ps1` under **Windows PowerShell 5.1** (the shell on an ATM, audit I-14);
3. builds two versions (0.1.0 and 0.2.0, with the CI run number as a pre-release tag) through `Build-AgentOnlyPackage.ps1`;
4. validates the artifacts: MSI exists, SHA-256 matches the `.sha256` file, administrative extract works, `ATM360.Agent.exe` is a 32-bit PE, no Explorer, certification tool, simulator or vendor-lab content, scripts and `SHA256SUMS.txt` present;
5. on the runner: installs 0.1.0 (checks service `ATM360Agent` exists, start type manual, LocalSystem, **not started**, version key, `ProgramData\ATM360`, `Program Files (x86)\ATM360\Agent`), upgrades to 0.2.0, tries a downgrade (must be refused, version unchanged), uninstalls (service gone, data folder kept);
6. uploads the MSIs, hashes, zips and the verbose `msiexec` logs as the `agent-msi` artifact.

### 3.2 Exact build steps (manual, Windows build PC)

1. Windows 10 or 11 x64, PowerShell 5.1 or 7, .NET 10 SDK (`dotnet --list-sdks` shows 10.0.x), internet access to NuGet for the win-x86 runtime pack.
2. `dotnet tool install --global wix --version 5.0.2`.
3. From the repo root: `.\deploy\atm\Build-AgentOnlyPackage.ps1 -Version 0.1.0-lab.1 -OutputRoot C:\build\out`.
4. Expected outputs in `C:\build\out`: `ATM360-agent-0.1.0-lab.1\` (staged tree with `agent\`, `scripts\`, `agent\SHA256SUMS.txt`), `ATM360-agent-0.1.0-lab.1.zip`, `ATM360-agent-0.1.0-lab.1-win-x86.msi`, `...msi.sha256`. Size: expect tens of MB (self-contained .NET 10, x86); record the real number.
5. `Get-AuthenticodeSignature` shows NotSigned (expected, see 3.4).

### 3.3 Requirements

| Item | Requirement |
|---|---|
| Build OS | Windows (the publish and WiX need it; the script is Windows paths) |
| .NET | 10 SDK (`net10.0`, per `NET-PLATFORM-DECISION.md`), win-x86 self-contained, no runtime on the ATM |
| WiX | v4 or v5 `wix` dotnet tool; source uses the v4 namespace. Pinned to 5.0.2 in CI |
| ATM | Windows 10 21H2 (build 19044) as on the DN200V; Windows PowerShell 5.1; local admin |
| Version | `deploy/VERSION` is `0.0.0-dev`; always pass `-Version` for a real build |

### 3.4 Signing (decision, not work)

Unsigned MSIs install fine from an elevated prompt on a lab ATM unless AppLocker or SmartScreen policy blocks them. For a 1-ATM lab pilot: record "unsigned, lab policy accepts" in the install record. A signing step (audit I-16, 4 hours) is needed before any production ATM.

### 3.5 Artifact validation checklist (every build)

- [ ] `.sha256` matches; `SHA256SUMS.txt` inside matches installed files (`Verify-Atm360AgentOnly.ps1`)
- [ ] 32-bit PE, version info equals the build version
- [ ] No lab content; all five scripts present
- [ ] Install, upgrade, downgrade refusal, uninstall rehearsal passed (CI job)
- [ ] Log of `msiexec` kept as evidence

**Output: PARTIALLY READY.** The CI job is green; the MSI has not been installed on the DN200V (workstream 4) and the install and rollback scripts have not run on Windows (the rehearsal above uses `msiexec` only). Remaining: about 1 hour to download the CI artifact for the lab; `Install-Atm360AgentOnly.ps1` and `Rollback-Atm360AgentOnly.ps1` rehearsal on the lab ATM, about 8 hours plus 0.5 lab day (audit I-15).

## 4. Workstream 4: service mode validation

### 4.1 Code review

| Part | Finding |
|---|---|
| Service startup | `AddWindowsService(ServiceName = "ATM360Agent")` in `AgentComposition`; interactive start still works. MSI registers it LocalSystem, demand start; the install script sets delayed auto start and restart recovery (1, 5, 15 minutes). |
| Discovery | `XfsEnvironmentDiscovery` reads `HKU\.DEFAULT\XFS\LOGICAL_SERVICES`. **LocalSystem's HKCU is `HKU\.DEFAULT`**, so the service should see the same names the Explorer saw. The 12-11 Agent run was a console run as Administrator, which does not prove this. |
| DLL and environment | `PATH` gets `C:\ProBase\bin` prepended for the process; a service has its own environment, so this is needed and already done. ProBase may also need its own environment variables or working directory; unknown. |
| Message pump | `ResilientMessagePump` with `requireTopLevel` for DN creates a hidden top-level window on a message thread. In a service that window lives on the service window station in session 0. |
| Event delivery | If the DN service provider posts events from inside the Agent's own process (provider DLL loaded by `msxfs.dll`), the window is reachable. If a ProBase process in the console session posts to our window handle, the post crosses a session boundary and fails silently. **Which one it is cannot be known from the repo.** |

### 4.2 Lab validation checklist (about 1 hour, DN200V, can use the existing test zip)

The MSI is not required for this test: the prebuilt `ATM360-Agent-DN200V-test.zip` already ran on the machine.

1. As admin: `sc.exe create ATM360AgentTest binPath= "C:\ATM360-Agent\ATM360.Agent.exe" start= demand obj= LocalSystem`, copy the same `appsettings.json` the console run used (or none; discovery needs none).
2. `ATM360.Agent.exe --discover-devices` run **as SYSTEM** (`psexec -s`, or a scheduled task as SYSTEM) and compare with the console list: same logical services?
3. `sc.exe start ATM360AgentTest`; check the log (`C:\ProgramData\ATM360\logs`) for: `XFS environment ... vendor profile DN`, `XFS manager started`, `Opened XFS service` for every configured device.
4. Open and close the safe door once. Journal must show raw events 301 and 302 (and 1301 and 1302 if CIM is monitored) and the `SafeOpen` condition raised and cleared.
5. `heartbeat.json`: state Running, `Xfs.OpenSessions` equals the device count, `CallsFailed` 0.
6. Stop the service: `Stopped` marker in the journal, no orphaned sessions (re-run the Explorer afterwards; it must still open all services).
7. Start/stop three times.

### 4.3 Expected outcomes and failure modes

| Failure | Symptom | Meaning | Interim fix (no redesign) |
|---|---|---|---|
| F1 No logical services | `--discover-devices` as SYSTEM lists nothing | Registry view differs for LocalSystem | Add the right hive to `Xfs:RegistrySearchRoots`, or set the `Monitoring:Devices` list by hand |
| F2 `msxfs.dll` or SP DLL load error | log: library not found or `-47`/`DLL init failed` | Environment or working directory differs | Service `Environment` multi-string value, or `Xfs:DllPath` |
| F3 Opens work, **no events** | Door test produces no journal event while the console run did | Session 0 window cannot receive posts | Run the Agent in the console session (scheduled task "at logon" for the ATM user, or the same account as ProBase), and record it as a pilot limitation |
| F4 Opens fail with a session or desktop error | `WFSOpen` returns a security or desktop code | SP needs an interactive desktop | Same as F3 |
| F5 Works, but the ATM application shows new errors | ATM log | See workstream 7 stop rule | Stop the Agent, report |

### 4.4 Evidence

Service log, journal excerpt, `heartbeat.json`, the `--discover-devices` output under SYSTEM, `sc qc` and `sc query` output, a note of the account used. Store in `vendor-lab/DN/evidence/service-mode-<date>/` and attach to `DN-GEN-002` and `DN-GEN-003`.

**Output: NOT READY.** Remaining: lab run (4.2), about 2 hours; if F3 or F4 occur, a documented console-session mode (config and install script change, about 6 hours). Files: `src/Host/ATM.Agent.Hosting/Composition.cs` (`AddAtm360Agent`), `deploy/atm/Install-Atm360AgentOnly.ps1`.

## 5. Workstream 5: XFS manager restart recovery

### 5.1 Current behavior (code)

- `XfsManager.StartAsync` runs `WFSStartUp` and `WFSCreateAppHandle` once; `_started` guards re-entry. `TearDownAsync` (which does `WFSCleanUp`) only runs on dispose or a failed start.
- `DeviceSupervisor.RunAsync` rebuilds only the device (`XfsDeviceFactory.CreateAsync`), which calls `manager.StartAsync` (no-op) then `WFSOpen` and `WFSRegister` again.
- `RecoveryClassifier.Classify`: fatal, cancelled and hung exceptions map to `Recreate`; transient, device fault and protocol errors map to `Retry`.
- Shared state: one manager, one pump window and one app handle for every device.

After a ProBase or XFS manager restart those three are stale; reopening on a stale application handle is unlikely to recover and the message pump registrations are tied to the old manager state. This is unproven on the DN200V, and it may turn out to work (the shared-memory manager might tolerate it). The test in 5.4 decides.

### 5.2 Interim mitigation (use for the first lab runs; about 4 hours)

Make a manager-level failure end the process so the service control manager restarts it cleanly: when every monitored device has been `Unreachable` for `Monitoring:RestartAfterAllUnreachable` (default off, lab value 5 minutes), call the existing `ISelfRestarter` (`HostSelfRestarter`, exits with code 1; the install script already sets restart recovery 1, 5, 15 minutes). Files: `src/Monitoring/ATM.Monitoring.Core/DeviceMonitoringService.cs` (new check in the supervision loop) and `MonitoringOptions.cs`. No XFS code changes. Without any code change the same effect is a watchdog scheduled task that reads `heartbeat.json` and runs `Restart-Service ATM360Agent` when no device is Connected for 5 minutes (script under `deploy/atm`, 2 hours).

### 5.3 Recovery implementation plan (before the 5-ATM pilot; about 12 hours)

1. `XfsManager`: add `Epoch` (int) and `ResetAsync(int observedEpoch, CancellationToken)`. Under `_lifecycle`: if `observedEpoch != Epoch`, return (another supervisor already reset). Otherwise close all sessions (mark them `Faulted`), `DestroyAppHandle`, `WFSCleanUp`, restart the pump (new window handle), `WFSStartUp` with the profile's attempts, `WFSCreateAppHandle`, `Epoch++`.
2. `XfsSession`: record the epoch it was opened in; any call on a session from an older epoch throws `XfsFatalException` so the supervisor recreates it immediately instead of waiting for the call to time out.
3. `DeviceSupervisor`: after `recoveryFailures >= ManagerResetAfterFailures` (default 3) with a fatal or hung cause, call `manager.ResetAsync(epoch)` once, then continue the normal recreate loop.
4. `AgentHealthMonitor`/heartbeat: show `Xfs.Epoch` and `Xfs.ManagerResets`.
5. No new vendor logic; the same path works for any vendor.

### 5.4 Required tests

| Test | Where | Content |
|---|---|---|
| Unit: reset runs once for N concurrent supervisors | `tests/XFS.Core.Tests` | fake `IXfsNativeApi`; epoch increments once |
| Unit: stale session throws fatal | same | session from epoch 0 after epoch 1 |
| Unit: reset order | same | `DestroyAppHandle`, `CleanUp`, `StartUp`, `CreateAppHandle` order and pump restart |
| Unit: supervisor triggers a reset after 3 recreate failures | `tests/ATM.Monitoring.Tests` | fake factory that fails until reset |
| Lab (GEN-004) | DN200V | see 5.5 |

### 5.5 Lab test (DN200V, 0.5 day, ATM out of service)

1. Baseline: all links Connected, a door event reaches the journal.
2. Stop the XFS manager service (or ProBase application, as the DN specialist directs); wait 2 minutes.
3. Start it. Time until every link is Connected again and a door event reaches the journal.
4. Repeat with a full ProBase restart and a service-provider restart if the DN specialist can do one.

Expected behavior: links go `Recovering`, then `Unreachable` after `UnreachableAfterRecoveryFailures`; `ConditionRaised Offline`; on return links `Connected`, `ConditionCleared`, events flow. **Pass for the 1-ATM pilot:** recovery within 5 minutes with either the in-process recovery or the interim restart, no manual action. **Pass for the 5-ATM pilot:** in-process recovery without an Agent restart.

**Output: NOT READY.** Remaining: interim (5.2) 4 hours; full (5.3, 5.4) 12 hours; lab 0.5 day. Files: `XfsManager.cs` (`StartAsync`, new `ResetAsync`), `XfsSession.cs`, `DeviceSupervisor.cs` (`RunAsync`), `RecoveryClassifier.Classify`, `DeviceMonitoringService.cs`.

## 6. Workstream 6: 24-hour soak validation

### 6.1 Is current telemetry enough?

| Need | Source today | Enough? |
|---|---|---|
| Liveness | `heartbeat.json` every 30 s (state, uptime, health) | Yes |
| Devices and reconnects | `Devices.Connected/Recovering/Unreachable` counts; `LinkChanged` events; log "rebuilding session, attempt N" | Yes, derive the reconnect count from the journal (below) |
| Event pipeline | `Received`, `Published`, `Dropped`, `QueueDepth`, `JournalFailures`, `PoisonEvents` | Yes |
| XFS | `OpenSessions`, `CallsFailed`, `WatchdogTrips` | Yes |
| Agent memory, CPU, handles, threads | **Not in the heartbeat** | **No, use PerfMon** (6.2); heartbeat addition is optional (audit I-11, 4 hours) |
| Logs | Daily rolling file, 14 days, Windows Event Log warnings and above | Yes |

**Verdict: sufficient for a soak with PerfMon.** No code change is required to run it.

### 6.2 PerfMon configuration

```bat
mkdir C:\ATM360Soak
logman create counter ATM360Soak -si 00:01:00 -f csv -o C:\ATM360Soak\perf -v nnnnnn ^
  -c "\Process(ATM360.Agent)\Private Bytes" "\Process(ATM360.Agent)\Working Set" "\Process(ATM360.Agent)\% Processor Time" ^
     "\Process(ATM360.Agent)\Handle Count" "\Process(ATM360.Agent)\Thread Count" "\Process(ATM360.Agent)\IO Data Bytes/sec" ^
     "\Memory\Available MBytes" "\Processor(_Total)\% Processor Time" "\LogicalDisk(C:)\% Free Space" "\LogicalDisk(C:)\Disk Bytes/sec"
logman start ATM360Soak
:: after 24 hours
logman stop ATM360Soak
```

Add the ATM application's main process (and the XFS host process the DN specialist names) to the same counter set so a leak in either is visible; do not guess process names. Instance names appear as `ATM360.Agent` for the service executable.

Heartbeat sampler (every 5 minutes, scheduled task, no code change):

```powershell
$d = 'C:\ATM360Soak\hb'; New-Item -ItemType Directory -Force $d | Out-Null
Copy-Item 'C:\ProgramData\ATM360\heartbeat.json' (Join-Path $d ("hb-{0:yyyyMMdd-HHmmss}.json" -f (Get-Date)))
```

(Confirm the heartbeat path from `Agent:DataDirectory`; default is under `C:\ProgramData\ATM360`.)

### 6.3 Soak procedure

1. Prerequisites: workstreams 3 and 4 passed (installed as service), ATM application running its normal idle loop, time sync on.
2. Hour 0: record `heartbeat.json`, `Get-Process ATM360.Agent` baseline, disk free, start PerfMon and the sampler.
3. Hours 6 and 18: open and close the safe door once and insert and remove a card once (feeds D3, D4). Log the times.
4. Every 4 hours: copy journal and log sizes, count `LinkChanged`, `ConditionRaised` and `ConditionCleared` per device (`Select-String` on the journal), note anything unexpected.
5. Hour 24: stop PerfMon, copy `C:\ATM360Soak`, the journal folder, the log folder, `heartbeat.json`, the ATM application log for the window. Do not stop the service before copying the final heartbeat.
6. Add each file with `add-evidence --case DN-GEN-005`.

### 6.4 Success and failure criteria

| Metric | Success | Failure |
|---|---|---|
| Agent process | Running 24 h, zero unplanned restarts | Any restart or crash |
| Private bytes | growth under 10 percent from hour 1 to 24, no monotonic climb | over 10 percent or steady growth |
| Handles, threads | flat within 5 percent | monotonic growth |
| CPU | average under 2 percent of one core, no 5-minute average over 10 percent | above |
| `Dropped`, `JournalFailures`, `PoisonEvents`, `CallsFailed`, `WatchdogTrips` | all 0 | any non-zero |
| Links | all Connected at the end; no `Unreachable`; `LinkChanged` only at the planned events | stuck `Recovering` over 5 minutes |
| False alerts | none (no `MediaJam`, `RetainBinFull`, `MechanicalError` while idle) | any |
| Disk | logs and journal within caps; C: free space not trending down | cap exceeded |
| ATM application | no new errors | any attributable error |

**Output: PARTIALLY READY.** Remaining: workstreams 3, 4 and 5 first. Optional heartbeat metrics: `src/Host/ATM.Agent.Hosting/Status.cs`, `AgentStatusProvider.GetStatus` (4 hours).

## 7. Workstream 7: 200 transaction observation

### 7.1 Read-only enforcement (verified in code)

| Protection | Where |
|---|---|
| Execute disabled | `XfsSession.AsyncExecuteAsync` throws unless `XfsOptions.EnableExecute`; default false; `ApplyXfs` in `Composition.cs` does not bind it, so no settings file can enable it |
| Execute policy allow-list | `XfsOptions.ExecutePolicy.IsAllowed` second guard |
| Sync execute not reachable | `WFSExecute` exists in `XfsNativeApi` only; the session API never calls it |
| No lock | no `WFSLock`, `WFSAsyncLock`, `WFSUnlock` anywhere |
| Event classes | `System | Service | User`; Execute events (PIN keys, card data) are not registered |
| Calls used | `WFSStartUp`, `CreateAppHandle`, `Open`, `Register`, `GetInfo` (status, CDM cash unit info), `FreeResult`, `Close`, `Deregister`, `CleanUp`; same set as the Explorer safety audit |
| Poll rate | 30 s default per device; `GetInfo` is non-blocking for the ATM application |
| PIN | `DN_EPPV8` and `DN_PinRm4V` excluded from the first lab configuration |

Residual risk that only a live run can settle: a second application opening the same logical services, and status reads during a card transaction, on this ProBase.

### 7.2 Test plan

Two runs of 200 transactions each on the same ATM, same operator, same card set: **control** (Agent stopped) and **observed** (Agent running as a service, all lab devices configured except PIN). Run the control first on the same day. Mix: 120 cash withdrawals (varied amounts, at least 20 at the maximum notes per dispense), 40 balance enquiries with receipt, 20 card retains or timeouts if the ATM application allows, 20 cancels at different screens.

**Stop rule:** stop immediately and stop the Agent if any transaction fails in a way the control run did not, or the ATM application logs an XFS error, device busy or lock error not seen in the control.

### 7.3 Control run template (`vendor-lab/DN/evidence/txn-200/control.csv`)

```csv
run,txn_no,start_utc,type,amount,card,result,duration_ms,device_errors,app_log_errors,operator_note
control,1,,withdrawal,,,,,,,
```

### 7.4 Metrics collection template (`observed.csv`, same columns, plus these per-run summary rows)

| Metric | Control | Observed | Limit |
|---|---|---|---|
| Transactions completed | | | equal |
| Success rate | | | equal |
| Mean duration (ms) | | | within 2 percent |
| 95th percentile duration | | | within 5 percent |
| ATM application log errors (count by message) | | | no new messages |
| Device error counts (dispenser, reader, printer) | | | equal |
| Agent `CallsFailed`, `WatchdogTrips` (heartbeat at start and end) | n/a | | 0 |
| Agent events not explained by a physical action | n/a | | 0 |
| Dispenser cash unit counts after each run, reconciled with notes dispensed | | | equal |

### 7.5 Acceptance criteria and evidence

200 of 200 observed transactions behave as in the control run, no new application error, no Agent alert without a physical cause. Evidence: both CSVs, both ATM application logs, Agent journal and logs, PerfMon file for the observed run, the cash reconciliation sheet, `add-evidence --case DN-GEN-006`.

**Output: PARTIALLY READY.** Code protections verified; live run missing. Remaining: lab day 1; files for any fix are `XfsSession.cs` (`AsyncExecuteAsync`) only if a regression is found.

## 8. Workstream 8: D1 to D6 certification execution

`vendor-lab/DN/results.json`: 54 of 54 `NotRun`; `environment` is `{}`. The Explorer run of 12:20 UTC found 6 pass, 2 fail, 5 manual, 2 n/a, but none of it is recorded in `results.json`, and observations from a read-only tool are not a verdict (`CertificationReport.md`). Recording uses `ATM360.VendorCertification add-evidence`, then `validate --root vendor-lab --vendor DN` and `report`.

| Id | Cases | Pass criteria | Evidence | Owner | Duration | Depends on |
|---|---|---|---|---|---|---|
| D1 Environment | `DN-GEN-001`, `002`, `003`, `007` | Model, firmware, ProBase version, ATM360 build recorded; DN vendor detected by the **Agent** (log line, not only the Explorer); XFS constants in `XfsStatusCodes.cs` compared with the DN headers, zero unresolved differences; extras captured | Filled `Environment/environment.md` and `results.json` environment block; header comparison sheet; Agent log excerpt; `CertificationReport.json` | Lab lead, DN specialist | 0.5 day | none |
| D2 Card reader | `DN-CR-001`, `002`, `006`; `003` or waiver; `004` waiver (no retain bin) | Section 1: three annotated cycles decode to the confirmed states with no jam or full signal; replay tests green | Raw exports, capture log, fixtures, test run | Test lead (CEN/XFS specialist reviews) | 0.5 day | D1 |
| D3 Safe door | `DN-CD-008`, `DN-SI-001`, `002`, `003`, `004`; printer cover case (new `DN-PR-007`) | CDM is authority for the safe door; CIM and CDM disagreement explained; cabinet door and tamper match the physical state; Agent raises and clears `SafeOpen` | Explorer exports before, during, after; Agent journal; photo or note of the physical state | Test lead, DN specialist | 0.5 day | D1 |
| D4 Events | new `DN-EV-001` (safe door), `DN-EV-002` (card, status-derived), `DN-EV-003` (printer) | Section 2.7 items 1, 3, 4, 6 for door entries; card transition proven by status; printer open and close either produce an event or are recorded as not observable | Explorer event export, Agent journal, replay fixtures, decoder tables with capture references | CEN/XFS specialist | 1 day | D2, D3, service mode |
| D5 Cash units | `DN-CD-001`, `002`, `003`, `005`, `007` | The 7 cash units read by the Agent (type, currency, count, status) equal the other test tool and the physical cassettes; low, empty, missing reflect | Full cash unit capture (not truncated at 4096 bytes), comparison table, photos | Test lead | 0.5 day | D1 |
| D6 Soak, restart, transactions | `DN-GEN-005`, `004`, `006` | Section 6.4, 5.5, 7.5 | PerfMon, heartbeat samples, journals, logs, both transaction CSVs | Release manager | 3 days elapsed (1 soak, 0.5 restart, 1 transactions, 0.5 review) | MSI, service mode, restart recovery, D1 to D5 |

Notes: cases not listed (`DN-CR-005` disconnect, `DN-CD-004` removed cassette, `DN-PR-*`, `DN-PN-*` PIN, barcode, camera) are **not** in the first-ATM minimum; record them `NotRun` with a reason, not Pass. `DN-CR-005` (reader powered off) and `DN-CD-004` need physical action and DN specialist approval.

### Certification readiness matrix

| | D1 | D2 | D3 | D4 | D5 | D6 |
|---|---|---|---|---|---|---|
| Procedure written | yes | yes (1.2) | yes | yes (2.5) | partly (extend capture) | yes (5.5, 6.3, 7.2) |
| Code needed | no | maybe (1.7) | no | yes (2.3 to 2.7) | no | restart (5.2) |
| Evidence in repo | partial | contradicting | partial (door events) | partial | partial | none |
| Lab days | 0.5 | 0.5 | 0.5 | 1 | 0.5 | 3 |
| Status | NOT READY | NOT READY | PARTIALLY READY | NOT READY | NOT READY | NOT READY |

## 9. Order of execution and dependencies (summary)

D1 first (everything references it), then D2, D3 and D5 in one lab visit, service-mode run in the same visit (it needs only the existing zip), then D4 after the decoders and catalog land, then the MSI rehearsal, then D6.

## 10. Workstream 9: single critical path to a 1-ATM DN lab pilot

Excluded: I-01 to I-03 (done), discovery, version negotiation, the false-jam change, I-16 (signing: decision only) and I-09, I-11, I-21 (optional). Included: I-04 to I-08, I-10 (interim), I-12 to I-15, I-17 to I-20.

| Step | Task | Audit ids | Owner | Hours | Lab time | Depends on | Go/No-Go criterion |
|---|---|---|---|---|---|---|---|
| 1 | **Done (PR #80, run 48822566547):** MSI CI job green; package tests green on PowerShell 5.1. Remaining: download the CI artifact for the lab | I-13, I-14 | DevOps | 1 | 0 | none | `agent-msi` job green on main |
| 2 | Environment block and first `results.json` entries; mark stale statements in `FINAL-VERDICTS.md` and the field findings | I-18, I-19 | Lab lead | 4 | 0.5 day (D1) | none | D1 cases recorded; header comparison done |
| 3 | Service-mode run with the existing test zip; PIN excluded from the config; hand-written `Monitoring:Devices` from `--discover-devices` | I-12, I-17, I-20 | Test lead | 4 | 0.25 day | step 2 | Section 4.2 passes: devices found, door events delivered as LocalSystem. If F3 or F4: stop, decide console-session mode |
| 4 | Card reader annotated capture, replay fixtures and tests; apply the `IdcMediaDn` change only if the capture confirms it | I-04, I-05 | Test lead, CEN/XFS specialist | 6 | 0.5 day (D2) | step 3 | Three annotated cycles decode to the confirmed states; no idle jam or full; fixtures green in CI |
| 5 | Safe door and printer cover captures; cash unit full capture | D3, D5 | Test lead | 2 | 1 day (D3, D5) | step 3 | CDM/CIM disagreement explained; tamper matches physical state; cash units match the other tool |
| 6 | DN decoders from the profile, catalog entries, `Detail` in the journal, fixtures, decoder binding test | I-06, I-07, I-08 | CEN/XFS specialist, developer | 14 | 1 day (D4) | steps 4 and 5 | Section 2.7 items 1, 3, 4, 6 met for door entries; replay fixtures green; `ClassDecoders` stays false |
| 7 | Interim restart mitigation (all-unreachable restart or watchdog task) | I-10 interim | Developer | 4 | 0 | step 3 | Unit test green; lab test in step 9 |
| 8 | MSI install, upgrade and rollback rehearsal on the lab ATM with the ATM application running | I-15 | DevOps, lab | 12 | 0.5 day | steps 1 and 3 | `Verify-Atm360AgentOnly.ps1` exit 0 after install, upgrade and rollback; ATM application unaffected |
| 9 | XFS manager restart test (GEN-004) | I-10 | Test lead | 2 | 0.5 day | steps 7 and 8 | Section 5.5 passes with the interim mitigation |
| 10 | 24-hour soak | D6 | Release manager | 3 | 1.5 days (1 run plus review) | steps 6, 8, 9 | Section 6.4 all success criteria |
| 11 | 200 transactions, control then observed | D6 | Test lead | 3 | 1 day | step 10 | Section 7.5 |
| 12 | Final certification entry and report: record D1 to D6, run `validate` and `report`, update readiness docs | I-18 | Lab lead | 3 | 0 | steps 2 to 11 | `validate --vendor DN` exit 0 for the minimum set, no exit 2 |
| **Total** | | | | **about 48** | **about 6 days** | | **GO for 1 ATM** |

The 5-ATM, 14-day pilot additionally needs: in-process restart recovery (5.3, 12 hours), signing (I-16), the optional heartbeat metrics (I-11), and a second ATM for the soak comparison.

## 11. Workstream 10: final GO / NO-GO

| Area | Verdict | Remaining work | File / class / method | Effort |
|---|---|---|---|---|
| DN CARD READER | **NOT READY** | Annotated capture, fixtures, confirm or fix the label of raw media 2 | `StatusMapping.cs` / `StatusMapping` / `IdcMediaDn`; `TranslatorTests.cs` | 6 h + 0.5 day |
| DN EVENTS | **NOT READY** | DN decoders from the profile, door catalog entries, `Detail` in the journal, printer and cash unit captures | `StandardDecoders.cs` / `CdmEventDecoder` ctor; `NotificationTranslator.cs` / `NotificationTranslator.Translate`; `Ingestion.cs` / `EventClassifier.Classify`; `Composition.cs` / `AddAtm360Agent` | 14 h + 1 day |
| AGENT MSI | **PARTIALLY READY** | CI build and MSI-level rehearsal green; install on the DN200V and the script rehearsal remain; record the unsigned decision | `Install-Atm360AgentOnly.ps1`; `Rollback-Atm360AgentOnly.ps1` | 1 h |
| LAB INSTALLATION | **NOT READY** | Rehearse install, upgrade, rollback, uninstall on the ATM | `Install-Atm360AgentOnly.ps1`; `Rollback-Atm360AgentOnly.ps1` | 12 h + 0.5 day |
| SERVICE MODE | **NOT READY** | Run as LocalSystem; fix F1 to F4 if they occur | `Composition.cs` / `AddAtm360Agent`; `ResilientMessagePump` | 2 to 8 h + 0.25 day |
| XFS RESTART | **NOT READY** | Interim mitigation, then manager reset | `XfsManager.cs` / `XfsManager` / `StartAsync`, new `ResetAsync`; `DeviceSupervisor.cs` / `DeviceSupervisor` / `RunAsync`; `RecoveryClassifier.Classify` | 4 h interim, 12 h full, 0.5 day |
| SOAK TEST | **PARTIALLY READY** | Procedure and PerfMon ready; blocked by MSI, service mode and restart; optional heartbeat metrics | `Status.cs` / `AgentStatusProvider` / `GetStatus` (optional) | 0 to 4 h + 1.5 days |
| TRANSACTION SAFETY | **PARTIALLY READY** | Live 200-transaction comparison | none unless a regression | 1 day |
| CERTIFICATION | **NOT READY** | Record D1 to D6 with evidence; run `validate` and `report` | `vendor-lab/DN/results.json`, `Environment/environment.md` | 3 h + the lab days above |
| **OVERALL DN PILOT** | **NOT READY** | Steps 1 to 12 in section 10 | | about 51 h and about 6 lab days |

A category becomes READY only with the evidence named in its section.
