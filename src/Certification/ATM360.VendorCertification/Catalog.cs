using Atm360.Devices;

namespace Atm360.VendorCertification;

/// <summary>
/// The certification test-case catalogue. One template set, instantiated per vendor, so every vendor is held to the same bar.
/// Vendor-specific facts (what a given SP reports for a given fault) are NOT asserted here: they are what the lab run establishes.
/// </summary>
public static class Catalog
{
    private const string Atm360Shows = "ATM360 (REST /api/v1/atms/{terminalId} and the dashboard) shows the same condition within two monitoring intervals, with no stale or contradictory value.";

    private static readonly EvidenceKind[] Std = [EvidenceKind.XfsTrace, EvidenceKind.AgentLog, EvidenceKind.ApiCapture];
    private static readonly EvidenceKind[] LogOnly = [EvidenceKind.AgentLog, EvidenceKind.ApiCapture];

    private sealed record Template(
        string Code,
        int Number,
        CertDevice? Device,
        string Category,
        string Title,
        bool Mandatory,
        Severity Severity,
        MonitorSupport Support,
        string[] Pre,
        string[] Steps,
        string Expected,
        string Criteria,
        EvidenceKind[] Evidence);

    private static readonly string[] Baseline = ["ATM360 agent installed and reporting (heartbeat visible in the dashboard).", "Device healthy, no open alerts for this device."];

    private static Template T(string code, int n, CertDevice? d, string cat, string title, bool mand, Severity sev, MonitorSupport sup, string[] steps, string expected, string criteria, EvidenceKind[]? ev = null, string[]? pre = null)
        => new(code, n, d, cat, title, mand, sev, sup, pre ?? Baseline, steps, expected, criteria, ev ?? Std);

    private static readonly Template[] Templates =
    [
        // Vendor level
        T("GEN", 1, null, "Mapping", "XFS constants match the vendor's SDK headers", true, Severity.Critical, MonitorSupport.Full,
            ["Open src/Devices/ATM.Devices.Xfs/XfsStatusCodes.cs.", "For every constant, find the same value in the vendor's xfs*.h headers shipped with the SP.", "Record each difference in the notes. Fix the constant, re-run the Phase 5 unit tests, rebuild the agent."],
            "No difference remains between the constants and the vendor headers.", "Zero unresolved differences. If any were found and fixed, the commit hash is in the notes.", [EvidenceKind.DeviceSnapshot]),
        T("GEN", 2, null, "Detection", "Vendor is recognised from the service provider description", true, Severity.Major, MonitorSupport.Full,
            ["Start the agent with automatic vendor detection.", "Read the detected vendor for each configured device from the API."],
            "Each device carries the expected VendorType.", "Detected vendor equals the expected one for all devices; otherwise an explicit vendor override is configured and recorded.", LogOnly),
        T("GEN", 3, null, "Environment", "Software versions are recorded", true, Severity.Major, MonitorSupport.Full,
            ["Record ATM model, firmware, XFS manager version, SP versions, Windows version and ATM360 build in results.json."],
            "All six environment fields filled.", "No field blank.", [EvidenceKind.DeviceSnapshot]),
        T("GEN", 4, null, "Resilience", "XFS manager stopped and restarted", true, Severity.Critical, MonitorSupport.Full,
            ["Stop the XFS manager service while the agent runs.", "Wait three monitoring intervals.", "Start the XFS manager again."],
            "The agent reports the XFS manager as unavailable, does not crash or leak handles, and resumes normal monitoring on its own.", "Unavailable condition visible in ATM360 within three intervals. Normal status resumes within two minutes of restart without an agent restart."),
        T("GEN", 5, null, "Resilience", "24-hour soak with the ATM application running", true, Severity.Major, MonitorSupport.Full,
            ["Run the ATM application and monitoring together for 24 hours with normal test transactions."],
            "No agent crash, no gaps in heartbeat longer than two intervals, memory growth under 10%.", "All three met, shown in the agent log and a process-memory capture.", [EvidenceKind.AgentLog, EvidenceKind.DeviceSnapshot]),
        T("GEN", 6, null, "Interference", "Monitoring does not disturb transactions", true, Severity.Critical, MonitorSupport.Full,
            ["Run 200 transactions covering card, PIN, dispense and receipt with the agent monitoring at its normal interval."],
            "No transaction failure or retry attributable to a monitoring session.", "Zero attributable failures, confirmed by the ATM application log.", [EvidenceKind.XfsTrace, EvidenceKind.AgentLog]),
        T("GEN", 7, null, "Mapping", "Vendor extra status (lpszExtra) captured", false, Severity.Minor, MonitorSupport.Full,
            ["Capture lpszExtra for each device in normal and one faulted state.", "Add proposed ExtraSignalRules to the vendor profile."],
            "Extra keys documented for the next release.", "Capture attached; rules proposed or 'none needed' stated.", [EvidenceKind.XfsTrace]),

        // Card reader
        T("CR", 1, CertDevice.CardReader, "Status", "Healthy reader with no card", true, Severity.Major, MonitorSupport.Full,
            ["Read the device status with no card inserted."], "Online, media not present, retain bin OK. " + Atm360Shows, "State Online, no open alerts."),
        T("CR", 2, CertDevice.CardReader, "Status", "Card inserted and held", true, Severity.Major, MonitorSupport.Full,
            ["Insert a test card and leave it held."], "Media reported present or entering, device not flagged as faulted.", "Media state matches the physical state; no false alert."),
        T("CR", 3, CertDevice.CardReader, "Fault", "Card jam", true, Severity.Critical, MonitorSupport.Full,
            ["Create a card jam per the vendor's safe test procedure."], "MediaJam signal raised; alert opened. " + Atm360Shows, "Alert opened within two intervals with the correct device and severity."),
        T("CR", 4, CertDevice.CardReader, "Fault", "Retain bin high and full", true, Severity.Major, MonitorSupport.Full,
            ["Fill the retain bin to the high threshold, then full (or use the vendor's simulation)."], "RetainBinHigh then RetainBinFull signals. " + Atm360Shows, "Each level reported once, in order."),
        T("CR", 5, CertDevice.CardReader, "Fault", "Reader disconnected or powered off", true, Severity.Critical, MonitorSupport.Full,
            ["Disconnect the reader (or power it off)."], "Device state Offline, PoweredOff or NoDevice as the SP reports it; ATM becomes Degraded or OutOfService per the status policy.", "Condition visible; the exact SP code is recorded in the notes."),
        T("CR", 6, CertDevice.CardReader, "Recovery", "Recovery after jam cleared", true, Severity.Major, MonitorSupport.Full,
            ["Clear the jam and reconnect."], "Device returns to Online and the alert resolves.", "Alert resolved within two intervals without a manual action in ATM360."),
        T("CR", 7, CertDevice.CardReader, "Fault", "Anti-skimming or fraud status", false, Severity.Minor, MonitorSupport.Full,
            ["Trigger the fraud or potential fraud state if the reader supports it."], "FraudSuspected signal.", "Signal raised, or the vendor states the state is not supported."),

        // Cash dispenser
        T("CD", 1, CertDevice.CashDispenser, "Status", "Baseline cassettes", true, Severity.Major, MonitorSupport.Full,
            ["Load known note counts in each cassette."], "Every cassette present, correct type, count equal to the physical count. " + Atm360Shows, "Counts exact, or the vendor's counting limitation is documented and accepted."),
        T("CD", 2, CertDevice.CashDispenser, "Fault", "Cassette low", true, Severity.Major, MonitorSupport.Full,
            ["Reduce a cassette to its low threshold."], "CashLow signal; cassette state Low.", "Alert opened once at the configured threshold."),
        T("CD", 3, CertDevice.CashDispenser, "Fault", "Cassette empty", true, Severity.Critical, MonitorSupport.Full,
            ["Empty a cassette."], "CashEmpty signal; the dispenser is reported as having no usable cash for that denomination.", "Alert opened; ATM status reflects it per the policy."),
        T("CD", 4, CertDevice.CashDispenser, "Fault", "Cassette removed", true, Severity.Critical, MonitorSupport.Full,
            ["Remove a cassette with the safe door open."], "Cash unit state Missing.", "Missing reported for the right cassette."),
        T("CD", 5, CertDevice.CashDispenser, "Fault", "Dispenser fault or stopped", true, Severity.Critical, MonitorSupport.Full,
            ["Induce a dispenser error (vendor safe procedure) or use the SP's test mode."], "Module state Fault or Stopped; device state HardwareError.", "Condition visible and ATM status derived per policy."),
        T("CD", 6, CertDevice.CashDispenser, "Fault", "Reject or retract bin high or full", true, Severity.Major, MonitorSupport.Full,
            ["Fill the reject or retract bin to high, then full."], "Bin states High then Full.", "Reported in order, no false Full."),
        T("CD", 7, CertDevice.CashDispenser, "Recovery", "Counts after replenishment", true, Severity.Major, MonitorSupport.Full,
            ["Replenish the cassettes and close the safe."], "Counts update and low or empty alerts resolve.", "Counts equal the physical counts; alerts resolved within two intervals."),
        T("CD", 8, CertDevice.CashDispenser, "Fault", "Safe door open", true, Severity.Major, MonitorSupport.Full,
            ["Open the safe door."], "SafeDoorOpen signal. " + Atm360Shows, "Raised on open, cleared on close."),

        // Recycler
        T("RC", 1, CertDevice.Recycler, "Status", "Baseline recycling units", true, Severity.Major, MonitorSupport.Full,
            ["Load known note counts in the recycling cassettes."], "Units typed Recycle, counts equal the physical count.", "Types and counts correct."),
        T("RC", 2, CertDevice.Recycler, "Fault", "Acceptor stopped or needs attention", true, Severity.Critical, MonitorSupport.Full,
            ["Induce an acceptor fault or use the SP's test mode."], "Acceptor module state Stopped or NeedsAttention.", "Visible and mapped; SP code recorded."),
        T("RC", 3, CertDevice.Recycler, "Fault", "Recycle unit full or high", true, Severity.Major, MonitorSupport.Full,
            ["Deposit notes until the unit is high, then full."], "Unit state High then Full.", "Reported in order."),
        T("RC", 4, CertDevice.Recycler, "Fault", "Recycle cassette missing", true, Severity.Critical, MonitorSupport.Full,
            ["Remove a recycling cassette."], "Cash unit state Missing.", "Reported for the right unit."),
        T("RC", 5, CertDevice.Recycler, "Status", "Counts after deposit and dispense cycle", true, Severity.Major, MonitorSupport.Full,
            ["Deposit 20 notes, dispense 10, compare counts."], "Counts match the physical totals.", "Exact match."),
        T("RC", 6, CertDevice.Recycler, "Fault", "Acceptor door open", false, Severity.Minor, MonitorSupport.Full,
            ["Open the acceptor door."], "Door state Open.", "Reported open and closed."),

        // Printer
        T("PR", 1, CertDevice.Printer, "Status", "Baseline with paper", true, Severity.Major, MonitorSupport.Full,
            ["Load a full roll."], "Paper Ok, device Online.", "State matches."),
        T("PR", 2, CertDevice.Printer, "Fault", "Paper low", true, Severity.Major, MonitorSupport.Full,
            ["Use a nearly empty roll or the SP's low-paper test."], "PaperLow signal.", "Alert opened once."),
        T("PR", 3, CertDevice.Printer, "Fault", "Paper out", true, Severity.Critical, MonitorSupport.Full,
            ["Remove the roll."], "PaperOut signal.", "Alert opened; receipt service impact reflected per policy."),
        T("PR", 4, CertDevice.Printer, "Fault", "Paper jam", true, Severity.Major, MonitorSupport.Full,
            ["Create a paper jam per the vendor's safe procedure."], "PaperJam or MediaJam signal.", "Alert opened."),
        T("PR", 5, CertDevice.Printer, "Fault", "Toner or ribbon low and out", false, Severity.Minor, MonitorSupport.Full,
            ["Applicable only to printers with toner or ribbon; otherwise mark NotApplicable with the printer type in the notes."], "TonerLow then TonerOut.", "Signals raised, or NotApplicable with a reason."),
        T("PR", 6, CertDevice.Printer, "Fault", "Printer disconnected", true, Severity.Major, MonitorSupport.Full,
            ["Disconnect the printer."], "Device state Offline, NoDevice or HardwareError.", "Visible, exact SP code recorded."),

        // PIN pad
        T("PN", 1, CertDevice.PinPad, "Status", "Encryptor ready", true, Severity.Major, MonitorSupport.Full,
            ["Read status with keys loaded."], "Encryptor Ready.", "State matches."),
        T("PN", 2, CertDevice.PinPad, "Fault", "Encryptor not initialised or not ready", true, Severity.Critical, MonitorSupport.Full,
            ["Use the test key-erase procedure on a lab unit only."], "EncryptorNotReady signal.", "Alert opened."),
        T("PN", 3, CertDevice.PinPad, "Fault", "PIN pad disconnected", true, Severity.Critical, MonitorSupport.Full,
            ["Disconnect the PIN pad."], "Device state Offline, NoDevice or HardwareError.", "Visible, SP code recorded."),
        T("PN", 4, CertDevice.PinPad, "Security", "No PIN or key material in logs or evidence", true, Severity.Critical, MonitorSupport.Full,
            ["Enter a test PIN and run a key exchange.", "Search the XFS trace, agent log and API capture for the PIN, key blocks and track data."], "None present in any artefact.", "Search finds nothing. Any hit is a Critical defect and the evidence must be destroyed.", [EvidenceKind.XfsTrace, EvidenceKind.AgentLog]),

        // SIU
        T("SI", 1, CertDevice.Siu, "Status", "Baseline sensors and doors", true, Severity.Major, MonitorSupport.Full,
            ["Close all doors; clear all sensors."], "Doors closed, sensors clear. Unfitted sensors reported NotAvailable, never Clear.", "States match, no Unknown for fitted items."),
        T("SI", 2, CertDevice.Siu, "Fault", "Cabinet door open", true, Severity.Major, MonitorSupport.Full,
            ["Open the cabinet door."], "CabinetDoorOpen signal.", "Raised on open, cleared on close."),
        T("SI", 3, CertDevice.Siu, "Fault", "Safe door open", true, Severity.Major, MonitorSupport.Full,
            ["Open the safe door."], "SafeDoorOpen signal.", "Raised on open, cleared on close."),
        T("SI", 4, CertDevice.Siu, "Fault", "Tamper sensor active", true, Severity.Critical, MonitorSupport.Full,
            ["Trigger the tamper sensor per the vendor's lab procedure."], "Tamper signal; ATM status OutOfService per policy.", "Raised and mapped."),
        T("SI", 5, CertDevice.Siu, "Fault", "Seismic, heat or proximity sensor", false, Severity.Minor, MonitorSupport.Full,
            ["Trigger each fitted sensor."], "Sensor state Active.", "Each fitted sensor reported; unfitted ones NotApplicable."),
        T("SI", 6, CertDevice.Siu, "Fault", "Power failure input", false, Severity.Major, MonitorSupport.Full,
            ["If the UPS or power-fail signal is wired to the SIU, remove mains power."], "Auxiliary power sensor Active; ATM360 raises a power alert.", "Raised, or NotApplicable when not wired."),
        T("SI", 7, CertDevice.Siu, "Fault", "Vandal shield state", false, Severity.Minor, MonitorSupport.Full,
            ["Open and close the vandal shield (if fitted)."], "Door state follows.", "Reported."),

        // Barcode reader (not monitored)
        T("BC", 1, CertDevice.BarcodeReader, "Interference", "Agent runs with the barcode reader present", true, Severity.Major, MonitorSupport.NotMonitored,
            ["Start the agent on an ATM with a barcode reader and read a barcode in the ATM application."], "The agent starts and monitors the other devices; the barcode read succeeds. The reader is not monitored today (see gap list).", "No crash, no read failure, no warning attributable to the reader.", LogOnly),
        T("BC", 2, CertDevice.BarcodeReader, "Gap", "Record the reader's status for a future release", false, Severity.Minor, MonitorSupport.NotMonitored,
            ["Capture WFS_INF_BCR_STATUS in normal and faulted states."], "Capture attached for the product backlog.", "Capture attached, or the vendor states no status is available.", [EvidenceKind.XfsTrace]),

        // Camera (not monitored)
        T("CM", 1, CertDevice.Camera, "Interference", "Agent runs with the camera present", true, Severity.Major, MonitorSupport.NotMonitored,
            ["Start the agent on an ATM with a camera and take a picture from the ATM application."], "The agent runs normally and the picture succeeds. The camera is not monitored today (see gap list).", "No crash, no failure attributable to the agent.", LogOnly),
        T("CM", 2, CertDevice.Camera, "Gap", "Record the camera's status for a future release", false, Severity.Minor, MonitorSupport.NotMonitored,
            ["Capture WFS_INF_CAM_STATUS in normal and faulted states."], "Capture attached for the product backlog.", "Capture attached, or the vendor states no status is available.", [EvidenceKind.XfsTrace]),

        // Deposit (partial)
        T("DP", 1, CertDevice.Deposit, "Status", "Baseline acceptor", true, Severity.Major, MonitorSupport.Partial,
            ["Read status with an empty deposit bin."], "Acceptor module Ok, door state known. A stand-alone deposit module is read through the CIM translator; it has no device class of its own yet.", "State matches the physical state."),
        T("DP", 2, CertDevice.Deposit, "Fault", "Deposit bin high or full", true, Severity.Major, MonitorSupport.Partial,
            ["Fill the bin to high, then full."], "Unit state High then Full.", "Reported in order."),
        T("DP", 3, CertDevice.Deposit, "Fault", "Acceptor stopped", true, Severity.Critical, MonitorSupport.Partial,
            ["Induce an acceptor fault or use the SP's test mode."], "Module state Stopped or NeedsAttention.", "Visible, SP code recorded."),
        T("DP", 4, CertDevice.Deposit, "Fault", "Jam in escrow", false, Severity.Major, MonitorSupport.Partial,
            ["Create an escrow jam per the vendor's safe procedure."], "Module NeedsAttention or Stopped. If the SP reports a jam only through an event, record it as a gap.", "Behaviour recorded; gap raised if not visible."),
        T("DP", 5, CertDevice.Deposit, "Status", "Counts after a deposit session", true, Severity.Major, MonitorSupport.Partial,
            ["Deposit 20 notes and compare counts."], "Counts match.", "Exact match."),
    ];

    private static readonly Dictionary<string, string> DeviceCode = new()
    {
        ["CR"] = "CR", ["CD"] = "CD", ["RC"] = "RC", ["PR"] = "PR", ["PN"] = "PN", ["SI"] = "SI", ["BC"] = "BC", ["CM"] = "CM", ["DP"] = "DP", ["GEN"] = "GEN",
    };

    public static IReadOnlyList<TestCase> For(VendorType vendor)
    {
        var folder = Vendors.Folder(vendor);
        var all = Templates.Select(t => new TestCase(
            $"{folder}-{DeviceCode[t.Code]}-{t.Number:000}",
            vendor,
            t.Device,
            t.Category,
            t.Title,
            t.Mandatory,
            t.Severity,
            t.Support,
            t.Pre,
            t.Steps,
            t.Expected,
            t.Criteria,
            t.Evidence)).ToList();
        return all;
    }

    /// <summary>Vendor-level cases belong to no device and are always in scope.</summary>
    public static bool IsVendorLevel(TestCase c) => c.Device is null;

    public static IReadOnlyList<TestCase> All() => Vendors.All.SelectMany(For).ToList();
}
