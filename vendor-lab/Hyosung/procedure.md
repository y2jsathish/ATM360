# Hyosung certification procedure

Generated from the catalogue. Mandatory cases must all pass for certification.

## Vendor level

### Hyosung-GEN-001 XFS constants match the vendor's SDK headers

- Category: Mapping | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Open src/Devices/ATM.Devices.Xfs/XfsStatusCodes.cs.
  2. For every constant, find the same value in the vendor's xfs*.h headers shipped with the SP.
  3. Record each difference in the notes. Fix the constant, re-run the Phase 5 unit tests, rebuild the agent.
- Expected: No difference remains between the constants and the vendor headers.
- Pass criteria: Zero unresolved differences. If any were found and fixed, the commit hash is in the notes.
- Evidence required: DeviceSnapshot

### Hyosung-GEN-002 Vendor is recognised from the service provider description

- Category: Detection | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Start the agent with automatic vendor detection.
  2. Read the detected vendor for each configured device from the API.
- Expected: Each device carries the expected VendorType.
- Pass criteria: Detected vendor equals the expected one for all devices; otherwise an explicit vendor override is configured and recorded.
- Evidence required: AgentLog, ApiCapture

### Hyosung-GEN-003 Software versions are recorded

- Category: Environment | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Record ATM model, firmware, XFS manager version, SP versions, Windows version and ATM360 build in results.json.
- Expected: All six environment fields filled.
- Pass criteria: No field blank.
- Evidence required: DeviceSnapshot

### Hyosung-GEN-004 XFS manager stopped and restarted

- Category: Resilience | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Stop the XFS manager service while the agent runs.
  2. Wait three monitoring intervals.
  3. Start the XFS manager again.
- Expected: The agent reports the XFS manager as unavailable, does not crash or leak handles, and resumes normal monitoring on its own.
- Pass criteria: Unavailable condition visible in ATM360 within three intervals. Normal status resumes within two minutes of restart without an agent restart.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-GEN-005 24-hour soak with the ATM application running

- Category: Resilience | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Run the ATM application and monitoring together for 24 hours with normal test transactions.
- Expected: No agent crash, no gaps in heartbeat longer than two intervals, memory growth under 10%.
- Pass criteria: All three met, shown in the agent log and a process-memory capture.
- Evidence required: AgentLog, DeviceSnapshot

### Hyosung-GEN-006 Monitoring does not disturb transactions

- Category: Interference | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Run 200 transactions covering card, PIN, dispense and receipt with the agent monitoring at its normal interval.
- Expected: No transaction failure or retry attributable to a monitoring session.
- Pass criteria: Zero attributable failures, confirmed by the ATM application log.
- Evidence required: XfsTrace, AgentLog

### Hyosung-GEN-007 Vendor extra status (lpszExtra) captured

- Category: Mapping | Recommended | Severity: Minor | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Capture lpszExtra for each device in normal and one faulted state.
  2. Add proposed ExtraSignalRules to the vendor profile.
- Expected: Extra keys documented for the next release.
- Pass criteria: Capture attached; rules proposed or 'none needed' stated.
- Evidence required: XfsTrace

## CardReader

### Hyosung-CR-001 Healthy reader with no card

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Read the device status with no card inserted.
- Expected: Online, media not present, retain bin OK. ATM360 (REST /api/v1/atms/{terminalId} and the dashboard) shows the same condition within two monitoring intervals, with no stale or contradictory value.
- Pass criteria: State Online, no open alerts.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CR-002 Card inserted and held

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Insert a test card and leave it held.
- Expected: Media reported present or entering, device not flagged as faulted.
- Pass criteria: Media state matches the physical state; no false alert.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CR-003 Card jam

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Create a card jam per the vendor's safe test procedure.
- Expected: MediaJam signal raised; alert opened. ATM360 (REST /api/v1/atms/{terminalId} and the dashboard) shows the same condition within two monitoring intervals, with no stale or contradictory value.
- Pass criteria: Alert opened within two intervals with the correct device and severity.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CR-004 Retain bin high and full

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Fill the retain bin to the high threshold, then full (or use the vendor's simulation).
- Expected: RetainBinHigh then RetainBinFull signals. ATM360 (REST /api/v1/atms/{terminalId} and the dashboard) shows the same condition within two monitoring intervals, with no stale or contradictory value.
- Pass criteria: Each level reported once, in order.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CR-005 Reader disconnected or powered off

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Disconnect the reader (or power it off).
- Expected: Device state Offline, PoweredOff or NoDevice as the SP reports it; ATM becomes Degraded or OutOfService per the status policy.
- Pass criteria: Condition visible; the exact SP code is recorded in the notes.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CR-006 Recovery after jam cleared

- Category: Recovery | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Clear the jam and reconnect.
- Expected: Device returns to Online and the alert resolves.
- Pass criteria: Alert resolved within two intervals without a manual action in ATM360.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CR-007 Anti-skimming or fraud status

- Category: Fault | Recommended | Severity: Minor | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Trigger the fraud or potential fraud state if the reader supports it.
- Expected: FraudSuspected signal.
- Pass criteria: Signal raised, or the vendor states the state is not supported.
- Evidence required: XfsTrace, AgentLog, ApiCapture

## CashDispenser

### Hyosung-CD-001 Baseline cassettes

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Load known note counts in each cassette.
- Expected: Every cassette present, correct type, count equal to the physical count. ATM360 (REST /api/v1/atms/{terminalId} and the dashboard) shows the same condition within two monitoring intervals, with no stale or contradictory value.
- Pass criteria: Counts exact, or the vendor's counting limitation is documented and accepted.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-002 Cassette low

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Reduce a cassette to its low threshold.
- Expected: CashLow signal; cassette state Low.
- Pass criteria: Alert opened once at the configured threshold.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-003 Cassette empty

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Empty a cassette.
- Expected: CashEmpty signal; the dispenser is reported as having no usable cash for that denomination.
- Pass criteria: Alert opened; ATM status reflects it per the policy.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-004 Cassette removed

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Remove a cassette with the safe door open.
- Expected: Cash unit state Missing.
- Pass criteria: Missing reported for the right cassette.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-005 Dispenser fault or stopped

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Induce a dispenser error (vendor safe procedure) or use the SP's test mode.
- Expected: Module state Fault or Stopped; device state HardwareError.
- Pass criteria: Condition visible and ATM status derived per policy.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-006 Reject or retract bin high or full

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Fill the reject or retract bin to high, then full.
- Expected: Bin states High then Full.
- Pass criteria: Reported in order, no false Full.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-007 Counts after replenishment

- Category: Recovery | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Replenish the cassettes and close the safe.
- Expected: Counts update and low or empty alerts resolve.
- Pass criteria: Counts equal the physical counts; alerts resolved within two intervals.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-CD-008 Safe door open

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Open the safe door.
- Expected: SafeDoorOpen signal. ATM360 (REST /api/v1/atms/{terminalId} and the dashboard) shows the same condition within two monitoring intervals, with no stale or contradictory value.
- Pass criteria: Raised on open, cleared on close.
- Evidence required: XfsTrace, AgentLog, ApiCapture

## Recycler

### Hyosung-RC-001 Baseline recycling units

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Load known note counts in the recycling cassettes.
- Expected: Units typed Recycle, counts equal the physical count.
- Pass criteria: Types and counts correct.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-RC-002 Acceptor stopped or needs attention

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Induce an acceptor fault or use the SP's test mode.
- Expected: Acceptor module state Stopped or NeedsAttention.
- Pass criteria: Visible and mapped; SP code recorded.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-RC-003 Recycle unit full or high

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Deposit notes until the unit is high, then full.
- Expected: Unit state High then Full.
- Pass criteria: Reported in order.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-RC-004 Recycle cassette missing

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Remove a recycling cassette.
- Expected: Cash unit state Missing.
- Pass criteria: Reported for the right unit.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-RC-005 Counts after deposit and dispense cycle

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Deposit 20 notes, dispense 10, compare counts.
- Expected: Counts match the physical totals.
- Pass criteria: Exact match.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-RC-006 Acceptor door open

- Category: Fault | Recommended | Severity: Minor | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Open the acceptor door.
- Expected: Door state Open.
- Pass criteria: Reported open and closed.
- Evidence required: XfsTrace, AgentLog, ApiCapture

## Printer

### Hyosung-PR-001 Baseline with paper

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Load a full roll.
- Expected: Paper Ok, device Online.
- Pass criteria: State matches.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PR-002 Paper low

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Use a nearly empty roll or the SP's low-paper test.
- Expected: PaperLow signal.
- Pass criteria: Alert opened once.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PR-003 Paper out

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Remove the roll.
- Expected: PaperOut signal.
- Pass criteria: Alert opened; receipt service impact reflected per policy.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PR-004 Paper jam

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Create a paper jam per the vendor's safe procedure.
- Expected: PaperJam or MediaJam signal.
- Pass criteria: Alert opened.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PR-005 Toner or ribbon low and out

- Category: Fault | Recommended | Severity: Minor | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Applicable only to printers with toner or ribbon; otherwise mark NotApplicable with the printer type in the notes.
- Expected: TonerLow then TonerOut.
- Pass criteria: Signals raised, or NotApplicable with a reason.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PR-006 Printer disconnected

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Disconnect the printer.
- Expected: Device state Offline, NoDevice or HardwareError.
- Pass criteria: Visible, exact SP code recorded.
- Evidence required: XfsTrace, AgentLog, ApiCapture

## PinPad

### Hyosung-PN-001 Encryptor ready

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Read status with keys loaded.
- Expected: Encryptor Ready.
- Pass criteria: State matches.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PN-002 Encryptor not initialised or not ready

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Use the test key-erase procedure on a lab unit only.
- Expected: EncryptorNotReady signal.
- Pass criteria: Alert opened.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PN-003 PIN pad disconnected

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Disconnect the PIN pad.
- Expected: Device state Offline, NoDevice or HardwareError.
- Pass criteria: Visible, SP code recorded.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-PN-004 No PIN or key material in logs or evidence

- Category: Security | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Enter a test PIN and run a key exchange.
  2. Search the XFS trace, agent log and API capture for the PIN, key blocks and track data.
- Expected: None present in any artefact.
- Pass criteria: Search finds nothing. Any hit is a Critical defect and the evidence must be destroyed.
- Evidence required: XfsTrace, AgentLog

## Siu

### Hyosung-SI-001 Baseline sensors and doors

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Close all doors; clear all sensors.
- Expected: Doors closed, sensors clear. Unfitted sensors reported NotAvailable, never Clear.
- Pass criteria: States match, no Unknown for fitted items.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-SI-002 Cabinet door open

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Open the cabinet door.
- Expected: CabinetDoorOpen signal.
- Pass criteria: Raised on open, cleared on close.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-SI-003 Safe door open

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Open the safe door.
- Expected: SafeDoorOpen signal.
- Pass criteria: Raised on open, cleared on close.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-SI-004 Tamper sensor active

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Trigger the tamper sensor per the vendor's lab procedure.
- Expected: Tamper signal; ATM status OutOfService per policy.
- Pass criteria: Raised and mapped.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-SI-005 Seismic, heat or proximity sensor

- Category: Fault | Recommended | Severity: Minor | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Trigger each fitted sensor.
- Expected: Sensor state Active.
- Pass criteria: Each fitted sensor reported; unfitted ones NotApplicable.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-SI-006 Power failure input

- Category: Fault | Recommended | Severity: Major | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. If the UPS or power-fail signal is wired to the SIU, remove mains power.
- Expected: Auxiliary power sensor Active; ATM360 raises a power alert.
- Pass criteria: Raised, or NotApplicable when not wired.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-SI-007 Vandal shield state

- Category: Fault | Recommended | Severity: Minor | ATM360 monitoring: Full
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Open and close the vandal shield (if fitted).
- Expected: Door state follows.
- Pass criteria: Reported.
- Evidence required: XfsTrace, AgentLog, ApiCapture

## BarcodeReader

### Hyosung-BC-001 Agent runs with the barcode reader present

- Category: Interference | Mandatory | Severity: Major | ATM360 monitoring: NotMonitored
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Start the agent on an ATM with a barcode reader and read a barcode in the ATM application.
- Expected: The agent starts and monitors the other devices; the barcode read succeeds. The reader is not monitored today (see gap list).
- Pass criteria: No crash, no read failure, no warning attributable to the reader.
- Evidence required: AgentLog, ApiCapture

### Hyosung-BC-002 Record the reader's status for a future release

- Category: Gap | Recommended | Severity: Minor | ATM360 monitoring: NotMonitored
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Capture WFS_INF_BCR_STATUS in normal and faulted states.
- Expected: Capture attached for the product backlog.
- Pass criteria: Capture attached, or the vendor states no status is available.
- Evidence required: XfsTrace

## Camera

### Hyosung-CM-001 Agent runs with the camera present

- Category: Interference | Mandatory | Severity: Major | ATM360 monitoring: NotMonitored
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Start the agent on an ATM with a camera and take a picture from the ATM application.
- Expected: The agent runs normally and the picture succeeds. The camera is not monitored today (see gap list).
- Pass criteria: No crash, no failure attributable to the agent.
- Evidence required: AgentLog, ApiCapture

### Hyosung-CM-002 Record the camera's status for a future release

- Category: Gap | Recommended | Severity: Minor | ATM360 monitoring: NotMonitored
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Capture WFS_INF_CAM_STATUS in normal and faulted states.
- Expected: Capture attached for the product backlog.
- Pass criteria: Capture attached, or the vendor states no status is available.
- Evidence required: XfsTrace

## Deposit

### Hyosung-DP-001 Baseline acceptor

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Partial
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Read status with an empty deposit bin.
- Expected: Acceptor module Ok, door state known. A stand-alone deposit module is read through the CIM translator; it has no device class of its own yet.
- Pass criteria: State matches the physical state.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-DP-002 Deposit bin high or full

- Category: Fault | Mandatory | Severity: Major | ATM360 monitoring: Partial
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Fill the bin to high, then full.
- Expected: Unit state High then Full.
- Pass criteria: Reported in order.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-DP-003 Acceptor stopped

- Category: Fault | Mandatory | Severity: Critical | ATM360 monitoring: Partial
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Induce an acceptor fault or use the SP's test mode.
- Expected: Module state Stopped or NeedsAttention.
- Pass criteria: Visible, SP code recorded.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-DP-004 Jam in escrow

- Category: Fault | Recommended | Severity: Major | ATM360 monitoring: Partial
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Create an escrow jam per the vendor's safe procedure.
- Expected: Module NeedsAttention or Stopped. If the SP reports a jam only through an event, record it as a gap.
- Pass criteria: Behaviour recorded; gap raised if not visible.
- Evidence required: XfsTrace, AgentLog, ApiCapture

### Hyosung-DP-005 Counts after a deposit session

- Category: Status | Mandatory | Severity: Major | ATM360 monitoring: Partial
- Preconditions:
  - ATM360 agent installed and reporting (heartbeat visible in the dashboard).
  - Device healthy, no open alerts for this device.
- Steps:
  1. Deposit 20 notes and compare counts.
- Expected: Counts match.
- Pass criteria: Exact match.
- Evidence required: XfsTrace, AgentLog, ApiCapture

