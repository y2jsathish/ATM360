namespace Atm360.StatusProjection;

/// <summary>Stored values of ref.ConnectivityState.</summary>
public enum Connectivity : byte
{
    Unknown = 0,
    Connected = 1,
    Silent = 2,
    Disconnected = 3,
}

/// <summary>Stored values of ref.OperationalState.</summary>
public enum Operational : byte
{
    Unknown = 0,
    InService = 1,
    Degraded = 2,
    OutOfService = 3,
    Maintenance = 4,
}

/// <summary>What one device means for the ATM. Distinct from the XFS device state, which is the raw input.</summary>
public enum DeviceVerdict
{
    /// <summary>Nothing reliable is known. Never counted as healthy and never counted as failed.</summary>
    Unknown = 0,
    Ok,
    /// <summary>Working but flagged: a user error, a raised alarm, or an open condition such as paper low.</summary>
    Warning,
    /// <summary>Cannot do its job: offline, powered off, removed, hardware error, fraud, or an OutOfService condition.</summary>
    Failed,
}

public static class DeviceClasses
{
    public const byte CardReader = 1, CashDispenser = 2, CashRecycler = 3, ReceiptPrinter = 4, PinPad = 5, Siu = 6, Other = 7;
}

/// <summary>The stored device status row plus the device's class. Values are the ref.DeviceState and ref.AlarmState numbers.</summary>
public sealed record DeviceFact(int DeviceId, byte DeviceClass, string LogicalName, byte State, byte Alarm, IReadOnlyCollection<string> Conditions, bool? TamperActive, DateTime? ObservedUtc)
{
    public bool HasStatus => ObservedUtc is not null;
}

/// <summary>A cash unit of a dispenser or recycler. <see cref="CashState"/> is ref.CashState: 3 Empty, 6 Inoperative, 7 Missing are "cannot dispense".</summary>
public sealed record CashFact(int DeviceId, byte CashState, byte CassetteType);

public sealed record AlertFact(byte MaxSeverity, int Count);

public sealed record DeviceStateResult(DeviceVerdict Verdict, bool IsStale, string Reason);

/// <summary>Everything the calculator needs about one ATM at one moment.</summary>
public sealed record AtmFacts
{
    public required int AtmId { get; init; }

    public required string TerminalId { get; init; }

    public required string Region { get; init; }

    public required byte VendorType { get; init; }

    public required DateTime NowUtc { get; init; }

    public DateTime? LastHeartbeatUtc { get; init; }

    public IReadOnlyList<DeviceFact> Devices { get; init; } = [];

    public IReadOnlyList<CashFact> Cash { get; init; } = [];

    public AlertFact? Alerts { get; init; }

    /// <summary>The operational conclusion the agent reported (AtmStateChanged), used only when no device status is known on the server.</summary>
    public Operational? AgentReported { get; init; }

    public string? AgentReportedReason { get; init; }

    public DateTime? MaintenanceStartUtc { get; init; }

    public DateTime? MaintenanceEndUtc { get; init; }

    public bool InMaintenance => MaintenanceStartUtc is { } s && MaintenanceEndUtc is { } e && s <= NowUtc && e > NowUtc;
}

public sealed record AtmStateResult(Connectivity Connectivity, Operational Operational, string? Reason, bool IsStale, IReadOnlyList<string> Contributors);

/// <summary>What is stored for the ATM now, so a change can be recognised.</summary>
public sealed record StoredStatus(Connectivity Connectivity, Operational Operational, string? Reason, DateTime SinceUtc);

public sealed record AtmRow(AtmFacts Facts, StoredStatus Stored);

/// <summary>One transition, as written to core.ATMStatusHistory and pushed to dashboards.</summary>
public sealed record AtmStatusChange(int AtmId, string TerminalId, string Region, byte VendorType, StoredStatus Previous, AtmStateResult Current, DateTime AtUtc, byte? HealthState);
