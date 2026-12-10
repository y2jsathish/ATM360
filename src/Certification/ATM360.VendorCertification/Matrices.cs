using Atm360.Devices;

namespace Atm360.VendorCertification;

public sealed record CapabilityRow(CertDevice Device, string XfsClass, string Capability, string Atm360Behaviour, MonitorSupport Support);

public sealed record MappingRow(string Mapper, string XfsClass, string Field, ushort Raw, string XfsName, string Atm360Value, string? Signal);

public sealed record XfsCompatRow(string XfsClass, string Device, string MinSpecVersion, string Notes);

/// <summary>
/// The three matrices. Capability and mapping rows describe what ATM360 does today and are the template the lab confirms per vendor.
/// Nothing here claims what a vendor's SP does: every vendor cell starts Unconfirmed.
/// </summary>
public static class Matrices
{
    public static IReadOnlyList<CapabilityRow> Capability { get; } =
    [
        new(CertDevice.CardReader, "IDC", "Device state", "DeviceState from WFS_INF_IDC_STATUS", MonitorSupport.Full),
        new(CertDevice.CardReader, "IDC", "Media position (present, jammed, entering, latched)", "MediaState; MediaJam signal", MonitorSupport.Full),
        new(CertDevice.CardReader, "IDC", "Retain bin level", "RetainBinHigh and RetainBinFull signals", MonitorSupport.Full),
        new(CertDevice.CashDispenser, "CDM", "Device and dispenser module state", "DeviceState; ModuleState", MonitorSupport.Full),
        new(CertDevice.CashDispenser, "CDM", "Cash unit status, type and count", "CashState per cassette; CashLow, CashEmpty, CashUnitFault signals", MonitorSupport.Full),
        new(CertDevice.CashDispenser, "CDM", "Safe and shutter door", "DoorState; SafeDoorOpen signal", MonitorSupport.Full),
        new(CertDevice.Recycler, "CDM+CIM", "Recycle units and acceptor module", "CassetteType.Recycle; ModuleState for the acceptor", MonitorSupport.Full),
        new(CertDevice.Printer, "PTR", "Device state, media, paper, toner", "PaperState, TonerState, MediaState; PaperLow, PaperOut, PaperJam, TonerLow, TonerOut signals", MonitorSupport.Full),
        new(CertDevice.PinPad, "PIN", "Device state and encryptor state", "EncryptorState; EncryptorNotReady signal", MonitorSupport.Full),
        new(CertDevice.Siu, "SIU", "Doors, indicators and auxiliary sensors", "DoorState; SensorState; CabinetDoorOpen, SafeDoorOpen, Tamper signals", MonitorSupport.Full),
        new(CertDevice.Deposit, "CIM", "Acceptor module and door", "ModuleState and DoorState through the CIM translator; no device class of its own yet", MonitorSupport.Partial),
        new(CertDevice.BarcodeReader, "BCR", "Not monitored", "None. The agent must tolerate the device; the gap is tracked", MonitorSupport.NotMonitored),
        new(CertDevice.Camera, "CAM", "Not monitored", "None. The agent must tolerate the device; the gap is tracked", MonitorSupport.NotMonitored),
    ];

    /// <summary>
    /// Raw XFS value to ATM360 value. Each row is exercised against the real <c>StatusMapping</c> by the test suite, so the matrix cannot drift from the code.
    /// </summary>
    public static IReadOnlyList<MappingRow> Mapping { get; } = BuildMapping();

    public static IReadOnlyList<XfsCompatRow> Compatibility { get; } =
    [
        new("IDC", "Card reader", "3.0", "Status layout checked against the 3.x specification (see the verify note in XfsStatusCodes.cs)."),
        new("CDM", "Cash dispenser", "3.0", "Cash unit info (category 303) is read for cassette counts."),
        new("CIM", "Cash acceptor / deposit", "3.0", "Read through the CIM translator."),
        new("PTR", "Printer", "3.0", "Supply arrays are fixed at 16 entries in the layout."),
        new("PIN", "PIN pad", "3.0", "Status only. No keys, PINs or secure-key data are ever read."),
        new("SIU", "Sensors and indicators", "3.0", "Door, indicator and auxiliary arrays are fixed at 16 entries."),
        new("BCR", "Barcode reader", "3.10", "Not monitored. Present only to prove the agent is not disturbed."),
        new("CAM", "Camera", "3.0", "Not monitored. Present only to prove the agent is not disturbed."),
    ];

    private static List<MappingRow> BuildMapping()
    {
        var r = new List<MappingRow>();

        void Add(string mapper, string cls, string field, params (ushort Raw, string Name, string Value, string? Signal)[] rows)
        {
            foreach (var (raw, name, value, signal) in rows)
            {
                r.Add(new MappingRow(mapper, cls, field, raw, name, value, signal));
            }
        }

        Add("DeviceState", "ALL", "Device state",
            (0, "ONLINE", "Online", null), (1, "OFFLINE", "Offline", null), (2, "POWEROFF", "PoweredOff", null), (3, "NODEVICE", "NoDevice", null),
            (4, "HWERROR", "HardwareError", null), (5, "USERERROR", "UserError", null), (6, "BUSY", "Busy", null),
            (7, "FRAUDATTEMPT", "FraudAttempt", "FraudSuspected"), (8, "POTENTIALFRAUD", "PotentialFraud", "FraudSuspected"));
        Add("CashUnitStatus", "CDM", "Cash unit status",
            (0, "OK", "Ok", null), (1, "FULL", "Full", null), (2, "HIGH", "High", null), (3, "LOW", "Low", null), (4, "EMPTY", "Empty", null),
            (5, "INOP", "Inoperative", null), (6, "MISSING", "Missing", null), (7, "NOVAL", "Unknown", null), (8, "NOREF", "Unknown", null), (9, "MANIP", "Manipulated", null));
        Add("CdmDoor", "CDM", "Safe door",
            (1, "NOTSUPPORTED", "NotAvailable", null), (2, "OPEN", "Open", null), (3, "CLOSED", "Closed", null), (4, "UNKNOWN", "Unknown", null));
        Add("CdmDispenser", "CDM", "Dispenser module",
            (0, "OK", "Ok", null), (1, "CUSTATE", "NeedsAttention", null), (2, "CUERROR", "Fault", null), (3, "CUSTOPPED", "Stopped", null), (4, "CUUNKNOWN", "Unknown", null));
        Add("CimAcceptor", "CIM", "Acceptor module",
            (0, "OK", "Ok", null), (1, "CUSTATE", "NeedsAttention", null), (2, "CUSTOPPED", "Stopped", null), (3, "CUUNKNOWN", "Unknown", null));
        Add("IdcMedia", "IDC", "Card media",
            (0, "PRESENT", "Present", null), (1, "NOTPRESENT", "NotPresent", null), (2, "JAMMED", "Jammed", null), (3, "NOTSUPP", "NotSupported", null),
            (4, "UNKNOWN", "Unknown", null), (5, "ENTERING", "Entering", null), (6, "LATCHED", "Latched", null));
        Add("RetainBin", "IDC", "Retain bin",
            (0, "OK", "Ok", null), (1, "NOTSUPP", "NotSupported", null), (2, "FULL", "Full", null), (3, "HIGH", "High", null), (4, "MISSING", "Missing", null));
        Add("PtrMedia", "PTR", "Paper media",
            (0, "PRESENT", "Present", null), (1, "NOTPRESENT", "NotPresent", null), (2, "JAMMED", "Jammed", null), (3, "NOTSUPP", "NotSupported", null), (4, "UNKNOWN", "Unknown", null), (5, "ENTERING", "Entering", null));
        Add("Paper", "PTR", "Paper supply",
            (0, "FULL", "Ok", null), (1, "LOW", "Low", null), (2, "OUT", "Out", null), (3, "NOTSUPP", "NotSupported", null), (4, "UNKNOWN", "Unknown", null), (5, "JAMMED", "Jammed", null));
        Add("Toner", "PTR", "Toner supply",
            (0, "FULL", "Ok", null), (1, "LOW", "Low", null), (2, "OUT", "Out", null), (3, "NOTSUPP", "NotSupported", null), (4, "UNKNOWN", "Unknown", null));
        Add("Encryptor", "PIN", "Encryptor",
            (0, "READY", "Ready", null), (1, "NOTREADY", "NotReady", null), (2, "NOTINIT", "NotInitialized", null), (3, "BUSY", "Busy", null), (4, "UNDEFINED", "Undefined", null));
        Add("SiuDoor", "SIU", "Door",
            (0, "NOTAVAIL", "NotAvailable", null), (1, "CLOSED", "Closed", null), (2, "OPEN", "Open", null), (3, "LOCKED", "Locked", null), (4, "BOLTED", "Bolted", null), (5, "TAMPERED", "Tampered", null));
        Add("SiuSensor", "SIU", "Sensor",
            (0, "NOTAVAIL", "NotAvailable", null), (1, "ACTIVE", "Active", null), (2, "CLEAR", "Clear", null));
        return r;
    }
}
