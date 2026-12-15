namespace Atm360.Devices;

/// <summary>Common part of every device status. Immutable; safe to cache and publish.</summary>
public abstract record DeviceStatusSnapshot
{
    public required DeviceClass DeviceClass { get; init; }

    public required DeviceState State { get; init; }

    /// <summary>The device state code exactly as the service provider reported it (kept for diagnostics and for vendor disputes).</summary>
    public int RawDeviceCode { get; init; }

    public required VendorType Vendor { get; init; }

    public required DateTimeOffset ObservedUtc { get; init; }

    /// <summary>Timestamp written by the service provider (ATM local time), when present and valid.</summary>
    public DateTime? DeviceTimestampLocal { get; init; }

    /// <summary>Conditions derived from this status. Empty means "nothing to report", not "all supported conditions were checked and are fine".</summary>
    public IReadOnlyList<DeviceSignal> Signals { get; init; } = [];

    /// <summary>Vendor extension data (the XFS lpszExtra key=value list), kept verbatim.</summary>
    public IReadOnlyDictionary<string, string> VendorExtras { get; init; } = EmptyExtras.Instance;

    public bool Has(DeviceSignal signal) => Signals.Contains(signal);
}

internal static class EmptyExtras
{
    public static readonly IReadOnlyDictionary<string, string> Instance = new Dictionary<string, string>(0);
}

public sealed record CashUnitSnapshot
{
    public required int Number { get; init; }

    public string? Name { get; init; }

    public string? UnitId { get; init; }

    public required CassetteType Type { get; init; }

    public string? Currency { get; init; }

    /// <summary>Face value of one note, in the currency's minor-unit-free integer form reported by the device (0 when mixed or unknown).</summary>
    public long Denomination { get; init; }

    public int Count { get; init; }

    public int InitialCount { get; init; }

    public int RejectCount { get; init; }

    public int Minimum { get; init; }

    public int Maximum { get; init; }

    /// <summary>What the device concluded.</summary>
    public CashState VendorState { get; init; }

    /// <summary>What ATM360 concludes from the counts and thresholds (Phase 2, section 6.2).</summary>
    public CashState DerivedState { get; init; }

    /// <summary>The state to act on: the worse of the two.</summary>
    public CashState State { get; init; }

    /// <summary>True when the device says Ok but the counts say Low or Empty. Raised as a data-quality warning, never silently resolved.</summary>
    public bool StatesDisagree { get; init; }

    /// <summary>Fill level in percent of <see cref="Maximum"/>, or null when no maximum is reported.</summary>
    public double? FillPercent => Maximum > 0 ? Math.Round(100.0 * Count / Maximum, 1) : null;
}

public sealed record CardReaderStatus : DeviceStatusSnapshot
{
    public MediaState Media { get; init; }

    public RetainBinState RetainBin { get; init; }

    public int RetainedCards { get; init; }
}

public record CashDispenserStatus : DeviceStatusSnapshot
{
    public DoorState SafeDoor { get; init; }

    public ModuleState Dispenser { get; init; }

    public IReadOnlyList<CashUnitSnapshot> Units { get; init; } = [];

    /// <summary>False when the cash unit list could not be read. Cash is then <b>unknown</b>, never assumed fine.</summary>
    public bool UnitsReported { get; init; }

    /// <summary>Worst state among configured dispensing units, ignoring NotConfigured (Phase 2, section 6.2).</summary>
    public CashState LowestCashState =>
        Units.Where(u => u.State != CashState.NotConfigured && u.Type is CassetteType.Dispense or CassetteType.Recycle or CassetteType.Coin)
            .Select(u => u.State)
            .DefaultIfEmpty(CashState.Unknown)
            .MinBy(CashStateRanking.Severity);
}

public sealed record CashRecyclerStatus : CashDispenserStatus
{
    public ModuleState Acceptor { get; init; }

    public DoorState AcceptorSafeDoor { get; init; }

    /// <summary>False when no cash-in module session was supplied; acceptor fields are then Unknown by construction.</summary>
    public bool AcceptorReported { get; init; }
}

/// <summary>Status of a cash-in module (XFS class CIM) monitored as its own device. Cash-unit data is not part of it: see <see cref="CashUnitsReported"/>.</summary>
public sealed record CashAcceptorStatus : DeviceStatusSnapshot
{
    public ModuleState Acceptor { get; init; }

    public DoorState SafeDoor { get; init; }

    /// <summary>True only when the CIM cash-unit list (category 1303) was read and decoded in this read. Cash counts are never inferred: false means "unknown".</summary>
    public bool CashUnitsReported { get; init; }

    /// <summary>The logical cash units as read. Empty when <see cref="CashUnitsReported"/> is false.</summary>
    public IReadOnlyList<CashAcceptorUnit> Units { get; init; } = [];

    /// <summary>Why the units were not reported, or decoding notes when they were. Empty when there is nothing to say.</summary>
    public IReadOnlyList<string> CashUnitDiagnostics { get; init; } = [];
}

public sealed record PaperSource(int Index, PaperState State);

public sealed record PrinterStatus : DeviceStatusSnapshot
{
    public MediaState Media { get; init; }

    /// <summary>Aggregate: Out only when every supported source is out; Low when any supported source is low or out.</summary>
    public PaperState Paper { get; init; }

    public IReadOnlyList<PaperSource> PaperSources { get; init; } = [];

    public TonerState Toner { get; init; }
}

public sealed record PinPadStatus : DeviceStatusSnapshot
{
    public EncryptorState Encryptor { get; init; }
}

public sealed record DoorReading(DoorType Type, DoorState State);

public sealed record SensorReading(SensorType Type, SensorState State);

public sealed record SiuStatus : DeviceStatusSnapshot
{
    public IReadOnlyList<DoorReading> Doors { get; init; } = [];

    public IReadOnlyList<SensorReading> Sensors { get; init; } = [];
}

public static class CashStateRanking
{
    /// <summary>Lower is worse. Used to pick the state that needs attention first.</summary>
    public static int Severity(CashState state) => state switch
    {
        CashState.Manipulated => 0,
        CashState.Inoperative => 1,
        CashState.Missing => 2,
        CashState.Empty => 3,
        CashState.Full => 4,
        CashState.Low => 5,
        CashState.High => 6,
        CashState.Unknown => 7,
        CashState.Ok => 8,
        CashState.NotConfigured => 9,
        _ => 7,
    };
}

public static class DeviceStateRanking
{
    /// <summary>Lower is worse. Used to combine the states of two modules that make up one logical device.</summary>
    public static int Severity(DeviceState state) => state switch
    {
        DeviceState.FraudAttempt => 0,
        DeviceState.PotentialFraud => 1,
        DeviceState.HardwareError => 2,
        DeviceState.PoweredOff => 3,
        DeviceState.NoDevice => 4,
        DeviceState.Offline => 5,
        DeviceState.UserError => 6,
        DeviceState.Unknown => 7,
        DeviceState.Busy => 8,
        DeviceState.Online => 9,
        _ => 7,
    };

    public static DeviceState Worst(DeviceState a, DeviceState b) => Severity(a) <= Severity(b) ? a : b;
}
