# ATM360 DN lab pilot: complete test plan

Date: 2026-12-11. Objective: **READY FOR 1 ATM DN LAB PILOT.** Built on your test plan document (`ATM360_DN_Lab_Pilot_Readiness_Test_Plan.docx`, seven priorities and the exit criteria), the audit (`DN-LAB-PILOT-READINESS-AUDIT.md`) and the execution plan (`DN-PILOT-EXECUTION-PLAN.md`). Installation steps are in `docs/deployment/DN-LAB-INSTALLATION-GUIDE.md`; this document only refers to them.

**How this relates to your document.** Your seven priorities and exit criteria are kept in full and in your order. Additions, each marked: a preparation phase (P0), the stop rule, explicit pass criteria, evidence names, and three corrections from the code and captures that change what you can expect (section 1).

## 1. Things this plan assumes differently from the document

1. **Card insert and remove will not appear as events.** The Explorer registered every event class during the 12:20 card test and received no card event, only status changes (`STATUS_CHANGE`, media 2, 6, 1, 6, 2). The reader pushes nothing while idle, and the Agent never issues a read command. So P2 and P3 prove card states from **status** (and the vendor extras `115000` and `115009`), not events. "Capture Raw Event ID" for card steps means: record that none arrived.
2. **Raw media 2 is the idle value, not "card in".** The repo's capture shows 2 on all three readers at idle, including the SAM slot. P2 settles the real meaning of 2, 6 and 1; do not assume the commit message's reading.
3. **The Agent will not show a card insert in its journal** (media is not a condition). Card evidence comes from the Explorer with Watch on (1 s polling). The Agent's card reader poll is set to 2 s in the lab configuration so the Agent can still see short states.
4. **XFS manager restart (P5) may fail on the first run.** The manager is started once and never re-initialised. That is a finding to document, and the interim mitigation (restart the service) is the expected recovery until the fix exists.
5. **The Explorer and the Agent must not run together.** P2 uses the Explorer with the Agent service stopped.

## 2. Roles, equipment, environment

| Role | Duties |
|---|---|
| Test lead | Runs the plan, keeps the evidence log, decides Pass or Fail per case |
| Operator | Physical actions (card, doors, printer cover, cassettes), calls states aloud |
| DN specialist | Approves ProBase and XFS manager stop and start, supplies headers and versions |
| CEN/XFS specialist | Reviews captures, event tables and mapping changes |
| Release manager | Installs, signs off exit criteria |

Equipment: the DN200V lab ATM (out of service), test cards (no real customer cards), test notes, a second person with a stopwatch, a USB stick or approved copy route for evidence, the packages in the installation guide (two MSI versions, scripts, `ATM360.Agent.exe`, the XFS Explorer build, the proven test zip as a fallback), access to the ATM application's own log.

## 3. Evidence rules (all priorities)

- Evidence folder per run: `C:\ATM360Evidence\<yyyymmdd>\<case-id>\`. File names start with the case id.
- Every physical action is written in `run-log.md` with wall-clock time (UTC and local) and who did it. Evidence without that log cannot be interpreted (the existing card capture failed this).
- Collect after each case: Agent log, journal folder, `heartbeat.json`, Windows Event Log export (`wevtutil epl Application C:\...\app.evtx "/q:*[System[Provider[@Name='ATM360 Agent']]]"`), screenshots, and for the Explorer the export folder.
- Record outcomes with the certification tool so the SHA-256 is kept: `ATM360.VendorCertification add-evidence --root vendor-lab --vendor DN --case <caseId> --kind <XfsTrace|AgentLog|DeviceSnapshot|Screenshot> --file <path>`, then `validate --root vendor-lab --vendor DN` and `report`.
- Mask the machine id as `ADB0XXXX` before anything leaves the lab. No card data, PIN or key material is captured by either tool; if any appears, delete the export and report it.
- Final results are copied into `vendor-lab/DN/` in the repository by the test lead (raw exports under `StatusCaptures/`, `EventCaptures/`, `evidence/`).

## 4. Stop rule

Stop at once (`Stop-Service ATM360Agent`, close the Explorer) and report if: the ATM application logs an XFS error, device busy or lock error that was not there before; a transaction or device operation fails in a way the baseline did not; a device behaves differently after the tool was started; or the tool appears to issue anything other than `StartUp`, `CreateAppHandle`, `Open`, `Register`, `GetInfo`, `FreeResult`, `Close`, `Deregister`, `CleanUp` (that would be a defect). Do not continue to the next priority until the cause is understood.

## 5. P0: preparation and baseline (not in your document; required)

| Id | Step | Expected | Evidence |
|---|---|---|---|
| P0-1 | Record the details in section 2 of the installation guide; fill the environment block (model, firmware, ProBase, ATM360 build) in the Explorer Settings and `vendor-lab/DN/Environment/environment.md` | All fields filled | environment.md, screenshot |
| P0-2 | Get and check the files (guide 3): two MSIs, hashes match | Hash match; both MSIs present | `Get-FileHash` output |
| P0-3 | Explorer baseline: Environment, Connect all, read status, Certification run | 11 of 11 services open; same result as 2026-12-11 (no regressions) | Explorer export `P0-baseline` |
| P0-4 | ATM application baseline: normal idle behaviour, one cash withdrawal and one balance enquiry with the ATM at idle, log copied | Works as before ATM360 | ATM log, notes |
| P0-5 | Clock and time zone noted; wall clock of the Explorer, Agent and operator log agree to 2 seconds | Agree | note |
| P0-6 | Compare DN xfs headers with `XfsStatusCodes.cs` (`DN-GEN-001`) | Zero unresolved differences, or a list of differences recorded | comparison sheet |

Exit of P0: the baseline matches the earlier field run and nothing unexplained was found. (P0-6 can run in parallel and must finish before the P3 table update.)

## 6. Priority 1: LocalSystem service test

Goal: the Agent runs as a Windows service under LocalSystem on the DN200V, discovers XFS and the devices, receives events, writes the journal. Duration about 1.5 hours. Depends on P0.

| Id | Step | Expected result | Evidence |
|---|---|---|---|
| LS-01 | Install the MSI per guide 6.1 (dry run, then real) | Install script ends "installed and healthy"; `Verify-Atm360AgentOnly.ps1` exit 0 | install transcript, `agent-msi-install-*.log` |
| LS-02 | `sc.exe qc ATM360Agent`, `sc.exe qfailure ATM360Agent`, `Get-CimInstance Win32_Service` | LocalSystem, delayed auto start, restart 1, 5, 15 min, state Running | output files |
| LS-03 | Discovery as SYSTEM: run `ATM360.Agent.exe --discover-devices` under SYSTEM (`psexec -s -i cmd` if available, or a one-time scheduled task running as SYSTEM writing to a file) and compare with the same command under the admin account | Same logical services (13 on the DN200V, 11 monitorable classes), profile `DN` | both outputs |
| LS-04 | Read the Agent log from service start | Lines: `XFS environment: manager DLL C:\ProBase\bin\msxfs.dll (version 1.12.0.2), vendor profile DN ... field verified true`; `XFS manager started. Version 3.00`; `Opened XFS service` for each configured device (4 devices, 5 sessions with the CIM); no errors | log |
| LS-05 | `heartbeat.json` after 60 seconds | State Running, Health Healthy (a brief Degraded "XFS manager has not started" in the first seconds is known and acceptable), `Devices.Connected` = 4, `Xfs.OpenSessions` = 5, `CallsFailed` 0, `Dropped` 0, `JournalFailures` 0 | heartbeat |
| LS-06 | Event reception: open the safe door, wait 10 s, close it; pull and push the dispenser | Journal shows `ServiceEvent` raw ids 301 and 302 (and 1301 and 1302 if the CIM is attached), `System DeviceStatusChanged` raw id 4, and condition `SafeOpen` raised then cleared; `Events.Received` increases | journal excerpt, screenshot of the door |
| LS-07 | Windows Event Log and Agent log review | No Error entries from `ATM360 Agent`; warnings explained | evtx, log |
| LS-08 | Stop and start the service three times (`Stop-Service`, `Start-Service`) | Clean stop (journal `Stopped` marker), clean start, all devices Connected within 60 s each time | transcript, heartbeat each time |
| LS-09 | Reboot the ATM (with the DN specialist's agreement), ATM application starts normally | Service starts after the XFS manager (delayed auto start), devices connect without manual action | log from boot |
| LS-10 | After the test: run the Explorer once (service stopped) | Still opens 11 of 11 services; no locked or busy services left behind | Explorer export |

**Pass:** LS-01 to LS-08 pass, LS-09 and LS-10 pass or have an accepted note. **Fail modes and actions:**

| Mode | Symptom | Action |
|---|---|---|
| F1 | No logical services found as SYSTEM | Record; add the right registry root to `Xfs:RegistrySearchRoots` or fix the device list by hand; re-run |
| F2 | DLL or `-47` errors | Check `PATH`, `Xfs:DllPath`; DN specialist to confirm the working directory and environment |
| F3 | Devices connected, **no events** while the console run had them | Session 0 window cannot receive the XFS messages. Record; fall back to a console-session start (scheduled task at logon of the ATM user) for the rest of the pilot and raise a defect |
| F4 | `WFSOpen` fails with a desktop or security code | Same as F3 |
| F5 | ATM application errors | Stop rule (section 4) |

## 7. Priority 2: card reader evidence capture

Goal: determine what each card reader media value means, from physical states you control. Duration about half a day. Depends on P0. **The Agent service is stopped; the Explorer runs alone.** Procedure also in `DN-PILOT-EXECUTION-PLAN.md` section 1.2.

Set-up: Explorer open, Connect all, open `DN_SecDipCardRdr`, `DN_SecDipCardRdr_SAM1`, `DN_IDCS8700`, Watch changes on (1 s), event monitor on, all event classes. Operator and caller with a stopwatch; `run-log.md` open.

For each state, hold at least 10 seconds, then press **Export** and write the time:

| Id | State to capture | Operator action |
|---|---|---|
| CR-01 | No card | Hands off, slot empty |
| CR-02 | Card at entry | Card in front of the slot, not touching |
| CR-03 | Half inserted | Card halfway into the dip slot |
| CR-04 | Fully inserted | Card fully in, held |
| CR-05 | Half removed | Pull the card back halfway |
| CR-06 | Removed | Card out, slot empty, hands off |
| CR-07 | Repeat CR-01 to CR-06 twice more | Same |
| CR-08 | Wrong way round (stripe up) once; card left in the mouth once | As described |
| CR-09 | Jam (only with the DN specialist, a damaged test card and an agreed recovery) | Otherwise record "jam not produced, waiver" |

For every state export: the status JSON, the **raw status bytes** (first 64 bytes), the vendor extras string, the trace, the event list for that window, and a screenshot of the Explorer showing the parsed view next to the time on the wall clock.

**Analysis (CEN/XFS specialist):** build the table `physical state | raw media | decoded | chip power | extra 115000 | extra 115009` for each reader. Decide: which raw word means idle, card in the slot, transient; whether the vendor extras are a more reliable card position than the media word; whether the SAM slot follows the main reader's extras.
**Pass:** each of the six states has a stable, repeatable signature in all three cycles; the meaning of media 2, 6 and 1 is written down; no idle read is `MediaJam` or `RetainBinFull`; a mapping decision is made (keep or change `StatusMapping.IdcMediaDn`). If the DN mapping on main labels idle as `Present`, open the one-line fix with the replay tests (execution plan 1.7) and re-run the Agent test after it. **Fail:** states cannot be told apart, or an idle reader raises a jam or full signal.
**Repository updates:** `vendor-lab/DN/StatusCaptures/idc-cycle-<n>-raw.json`, `card-capture-log.md`, `EventCaptures/idc-events.json`, fixtures under `tests/ATM.Devices.Tests/Fixtures/dn200v/`, unit tests (execution plan 1.5 and 1.6). Cases: `DN-CR-001`, `002`, `006` (and `003` if CR-09 ran).

**Agent re-check after P2 (30 minutes):** restart the Agent service and repeat CR-01, CR-04, CR-06 once. Expect the Agent to hold the reader Online and Healthy through all states with no alert; note that card movement is not journaled.

## 8. Priority 3: event validation

Goal: capture raw ids, classes and payloads for the events in your list and update the DN decoder tables. Duration about 1 day. Depends on P1 and P2 (so that the door events are known to work as a service) and P0-6 (headers).

Run each action three times with the Explorer event monitor on (Agent stopped), then once more with the Agent service running to see what the journal shows.

| Id | Action | Record | Expected, from what is already known |
|---|---|---|---|
| EV-01 | Safe door open, then close | Raw id, class, service, payload bytes, decoded name, status change | CDM 301 and 302, CIM 1301 and 1302, Service class, no payload; `SafeDoorOpen` condition; CDM goes Offline with `OPEN_SWITCH` while open |
| EV-02 | Cabinet door open, then close | Same, plus SIU doors and sensors | Not captured before. Expect a SIU status change, maybe an SIU event; record whichever occurs |
| EV-03 | Printer cover open, then close | Same, plus PTR status raw and extras | Not captured before; an event, a status or extra change, or nothing. If nothing changes, record "not observable" |
| EV-04 | Card insert and remove (from P2) | Whether any IDC event arrives | None expected |
| EV-05 | Dispenser pull and push | CDM 319 and CIM 1318 with the **full** payload | Seen before; payload was truncated at 1 KB; use the memory export |
| EV-06 | Tamper sensor test only if the DN specialist allows | SIU sensor change, events | Optional |

For each event produce one row: `service | raw event id | event class (Execute/Service/User/System) | payload size and hex | header name from the DN headers | decoded name | verified (capture id)`. Source of ids: the capture. Source of names: the header (P0-6). Anything seen only once or without a header name stays unverified.

**Update the DN decoder tables** only with verified rows (execution plan 2.3): `DnCdmEventDecoder` with 301 and 302, `DnCimEventDecoder` with 1301 and 1302, others added as verified. `Xfs:Events:ClassDecoders` remains **false**. Build fixtures from the exports (`tests/XFS.Core.Tests/Fixtures/dn200v/events-*.jsonl`) and the replay tests.
**Pass:** door open and close verified with named, replayable events; cabinet door and printer cover either verified or recorded as not observable with the evidence; the journal shows the named event for each verified id (needs the `Detail` change, execution plan 2.7 item 6). **Fail:** ids vary between runs, or a verified decoder mislabels an event in replay.
Before `ClassDecoders=true`: all conditions in execution plan 2.7.

## 9. Priority 4: MSI validation on the DN ATM

Goal: the install, upgrade, rollback and uninstall paths work on the real ATM, with the configuration preserved. Duration about half a day. Depends on P1 (v1 already installed) and a second version.

| Id | Step | Expected | Evidence |
|---|---|---|---|
| MSI-01 | Start state: v0.1.0 installed and healthy (from LS-01); note the journal's last sequence number and the configuration hash | Recorded | note |
| MSI-02 | Upgrade: run the install script with the 0.2.0 MSI | Exit 0; `Verify` pass; version key 0.2.0; same `appsettings.Local.json` (hash equal); journal sequence continues; `installers\0.1.0` exists; service Running without a reboot | transcript, hashes, journal |
| MSI-03 | Downgrade attempt: `msiexec /i` with the 0.1.0 MSI | Refused by Windows Installer; still 0.2.0 | log |
| MSI-04 | Failed upgrade: install the 0.2.0 MSI with a deliberately invalid configuration (for example an AgentId with a space) | Install script stops before any change (rule AGT-001); nothing changed | transcript |
| MSI-05 | Rollback with `-DryRun`, then real: `Rollback-Atm360AgentOnly.ps1` | Back on 0.1.0, configuration restored, service Running, `Verify` pass, journal and logs kept | transcripts, version key |
| MSI-06 | Automatic rollback: install 0.2.0 again with a configuration that passes the guard but makes the Agent unhealthy (for example a non-existent `LogicalName`) | Health check fails; the script rolls back by itself to 0.1.0 | transcript |
| MSI-07 | Uninstall: `Uninstall-Atm360AgentOnly.ps1` | Service gone, program files gone, `C:\ProgramData\ATM360` kept; ATM application and XFS untouched | `sc query`, folder listing, Explorer open check |
| MSI-08 | Reinstall 0.1.0 with the saved configuration | Back to healthy; all devices connect | transcript |
| MSI-09 | Service creation and configuration after each step | LocalSystem, delayed auto, recovery 1, 5, 15 min, event source present | `sc qc`, `sc qfailure` |
| MSI-10 | Optional: `Uninstall ... -RemoveData` at the very end of the whole programme | Data folder removed | listing |

**Pass:** MSI-01 to MSI-09 pass. If rollback fails because the previous MSI is missing, keep a copy of every released MSI outside the ATM as a standing rule. Cases: no DN case id exists; record under `DN-GEN-002` and `003` with the logs, and report the result in the pilot record.

## 10. Priority 5: XFS manager restart test

Goal: the Agent detects loss of XFS and recovers, and the behaviour is documented. Duration half a day. Depends on P1 and P4, and requires the DN specialist's permission (it stops XFS for the ATM application). `DN-GEN-004`.

| Id | Step | Expected behaviour | Pass criterion |
|---|---|---|---|
| RS-01 | Baseline: all links Connected; a door event reaches the journal | | |
| RS-02 | Stop the XFS manager (the way the DN specialist directs); wait 2 minutes | Links go `Recovering`, then `Unreachable` after the configured number of failed recoveries; conditions `Offline` raised; Agent stays Running; no crash, no hang | Agent process alive, heartbeat file keeps updating, no unhandled exception |
| RS-03 | Start the XFS manager; time the recovery | Links return to Connected; `ConditionCleared`; a door event reaches the journal | **Pass (1 ATM): all Connected and events flowing within 5 minutes without anyone touching the Agent, or within 5 minutes after a service restart, with the behaviour recorded.** |
| RS-04 | If RS-03 did not recover by itself: `Restart-Service ATM360Agent` | Recovery after the restart | Document: needed or not |
| RS-05 | ProBase restart (full application restart) as RS-02 and RS-03 | Same | Same |
| RS-06 | Temporary disconnect: if a remote service provider exists, drop it for 10 seconds; otherwise skip and record why | `Retry` path; brief `Recovering`; back to Connected | Back within 1 minute |
| RS-07 | Repeat RS-02 and RS-03 twice | Same each time | Repeatable |
| RS-08 | Check ATM application behaviour after XFS returns | Normal | No new errors from the Agent |

Collect: the Agent log through the whole window (look for "rebuilding session, attempt N"), journal, heartbeat samples every 10 seconds (a one-line loop is enough), screenshots. Expected finding on a first run: the Agent re-opens sessions but may stay stale after a manager restart because `WFSStartUp` is not repeated; if so, the interim mitigation (restart on all-unreachable, or the watchdog task, execution plan 5.2) becomes a pilot prerequisite. Report the exact sequence either way.

## 11. Priority 6: 24-hour soak

Goal: no crash, leak or hung thread in 24 hours. Depends on P1, P2 (false alerts), P4 and P5 behaviours known. `DN-GEN-005`. Detailed in execution plan section 6; the checklist:

| Id | Step |
|---|---|
| SK-01 | Before: reboot not needed; note Agent PID, private bytes, handles, threads, journal and log sizes, free disk; ATM application at its normal idle loop |
| SK-02 | Start PerfMon: `logman create counter ATM360Soak -si 00:01:00 -f csv -o C:\ATM360Soak\perf -v nnnnnn -c "\Process(ATM360.Agent)\Private Bytes" "\Process(ATM360.Agent)\Working Set" "\Process(ATM360.Agent)\% Processor Time" "\Process(ATM360.Agent)\Handle Count" "\Process(ATM360.Agent)\Thread Count" "\Process(ATM360.Agent)\IO Data Bytes/sec" "\Memory\Available MBytes" "\Processor(_Total)\% Processor Time" "\LogicalDisk(C:)\% Free Space"` then `logman start ATM360Soak`. Add the ATM application's process and the XFS host process the DN specialist names |
| SK-03 | Scheduled task every 5 minutes copying `heartbeat.json` to `C:\ATM360Soak\hb\` with a timestamp |
| SK-04 | Hour 6 and hour 18: open and close the safe door once, insert and remove a card once; write the times |
| SK-05 | Every 4 hours: journal and log sizes, count of `LinkChanged`, `ConditionRaised`, `ConditionCleared`; any anomaly noted |
| SK-06 | Hour 24: `logman stop ATM360Soak`, copy the perf file, heartbeats, journal, logs, ATM application log; do not stop the service before copying the last heartbeat |

**Pass:** Agent Running 24 hours with no unplanned restart; private bytes grow less than 10 percent from hour 1 to 24 with no steady climb; handles and threads flat within 5 percent; average CPU under 2 percent of one core with no 5-minute average over 10 percent; `Dropped`, `JournalFailures`, `PoisonEvents`, `CallsFailed`, `WatchdogTrips` all 0; all links Connected at the end and `LinkChanged` only for planned actions; no false jam, retain bin full or mechanical error while idle; logs and journal within their caps; no ATM application error attributable to ATM360. **Fail:** any of those not met. Telemetry sufficiency: the heartbeat has no memory or CPU figures, so PerfMon is mandatory; the missing reconnect counter is derived from `LinkChanged` in the journal.

## 12. Priority 7: 200 transaction observation

Goal: no impact on transactions, devices or locks. `DN-GEN-006`. Depends on P6 (or at least P1 and P5 for the first confidence run). Detailed in execution plan section 7.

| Id | Step |
|---|---|
| TX-01 | **Control run first, same day, same operator:** Agent service stopped; 200 transactions (120 withdrawals with varied amounts, 40 balance enquiries with receipt, 20 cancels at different screens, 20 card retain or timeout cases if the application allows). Record every transaction in `control.csv` |
| TX-02 | Start the Agent service; confirm all devices Connected, `Xfs.CallsFailed` 0 |
| TX-03 | **Observed run:** the same 200 transactions, same operator, same cards, Agent running, PerfMon on. Record in `observed.csv` |
| TX-04 | Reconcile cash: notes dispensed against cash unit counts, both runs |
| TX-05 | Compare: success rate, mean and 95th percentile duration, ATM application log errors by message, device error counts, Agent `CallsFailed` and `WatchdogTrips` at start and end, Agent alerts and their physical cause |

`control.csv` and `observed.csv` columns: `run,txn_no,start_utc,type,amount,card,result,duration_ms,device_errors,app_log_errors,operator_note`.

**Pass:** 200 of 200 transactions equal to the control in result; mean duration within 2 percent and 95th percentile within 5 percent; no new ATM application log message; no device error that the control did not have; cash reconciles; no lock, busy or reader or dispenser impact; Agent `CallsFailed` 0 and `WatchdogTrips` 0; no Agent alert without a physical cause. **Fail:** any difference not explained and accepted by the DN specialist. The stop rule applies throughout.

## 13. DN pilot ready exit criteria

| Your criterion | Closed by | Needed evidence |
|---|---|---|
| LocalSystem Service Test Passed | LS-01 to LS-10 | install transcript, logs, journal, heartbeat, `sc` output |
| Card Reader Evidence Captured | CR-01 to CR-08, analysis, fixtures, tests | raw exports, capture log, fixtures, test run |
| Event Validation Completed | EV-01 to EV-05, decoder tables, fixtures | event exports, verified table, replay tests green |
| MSI Install/Upgrade/Rollback Passed | MSI-01 to MSI-09 | transcripts, version keys, hashes |
| XFS Restart Recovery Verified | RS-01 to RS-08 | log through the window, heartbeats, recorded behaviour |
| 24 Hour Soak Test Passed | SK-01 to SK-06 and criteria | PerfMon file, heartbeats, journal, logs |
| 200 Transaction Observation Passed | TX-01 to TX-05 | both CSVs, ATM logs, cash reconciliation |

**GO for the 1 ATM DN lab pilot only when all seven are Passed, the evidence is in `vendor-lab/DN` with SHA-256 recorded (`add-evidence`), `ATM360.VendorCertification validate --root vendor-lab --vendor DN` exits 0 for the minimum set, and the test lead, DN specialist and release manager have signed.** Anything open stays NOT READY.

## 14. Schedule (one ATM)

| Day | Work |
|---|---|
| 1 morning | P0, P1 |
| 1 afternoon | P2 capture |
| 2 | P2 analysis and fixture, P3 captures; code changes (mapping, decoders) happen between days, with CI green |
| 3 morning | Re-run P1 LS-06 and P2 agent check with the changed code; P4 |
| 3 afternoon | P5 |
| 4 to 5 | P6 (24 h) |
| 6 | P7 (control, then observed) and sign-off |

About 6 lab days plus about 48 engineering hours (execution plan section 10).

## 15. Sign-off sheet

| Item | Result (Pass / Fail / Waiver) | Evidence folder | Name | Date |
|---|---|---|---|---|
| P0 baseline | | | | |
| P1 LocalSystem service | | | | |
| P2 card reader | | | | |
| P3 events | | | | |
| P4 MSI | | | | |
| P5 XFS restart | | | | |
| P6 soak | | | | |
| P7 200 transactions | | | | |
| Overall: READY FOR 1 ATM DN LAB PILOT | | | | |
