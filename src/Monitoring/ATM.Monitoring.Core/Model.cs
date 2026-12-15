using Atm360.Devices;

namespace Atm360.Monitoring;

/// <summary>The conditions the brief asks to monitor (Phase 6), plus the two this engine needs to be honest: Fraud and Unreachable.</summary>
public enum MonitoredCondition
{
    Online = 1,
    Offline,
    MechanicalError,
    HardwareError,
    Warning,
    /// <summary>The device cannot do its job (down, absent, or no denomination left to dispense). ATM-level Out Of Service is derived from these.</summary>
    OutOfService,
    CashLow,
    CashEmpty,
    PaperLow,
    PaperOut,
    Tamper,
    DoorOpen,
    SafeOpen,
    FraudSuspected,
    /// <summary>No fresh status: the link is down or the last status is too old. Distinct from Offline, which the device itself reports.</summary>
    Unreachable,
}

/// <summary>Phase 2 SeverityLevel. Provisional here; the severity matrix is finalised in Phase 11.</summary>
public enum SeverityLevel
{
    Info = 0,
    Warning,
    Minor,
    Major,
    Critical,
}

public sealed record ConditionFinding(MonitoredCondition Condition, SeverityLevel Severity, string Detail);

/// <summary>0 to 100 (Phase 2 value object).</summary>
public readonly record struct HealthScore
{
    public HealthScore(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100);
        Value = value;
    }

    public int Value { get; }

    public HealthState State => Value switch
    {
        >= 80 => HealthState.Healthy,
        >= 50 => HealthState.Degraded,
        _ => HealthState.Critical,
    };

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public enum HealthState
{
    Unknown = 0,
    Healthy,
    Degraded,
    Critical,
}

public enum OperationalState
{
    Unknown = 0,
    InService,
    Degraded,
    OutOfService,
    Maintenance,
}

/// <summary>State of the supervisor's link to one device.</summary>
public enum DeviceLinkState
{
    /// <summary>Registered, no status yet.</summary>
    Connecting = 0,
    Connected,
    /// <summary>Reads are failing; the session is being rebuilt.</summary>
    Recovering,
    /// <summary>Recovery has failed repeatedly. Probing continues at the maximum back-off.</summary>
    Unreachable,
    /// <summary>The XFS configuration or protocol is wrong for this device; retrying fast will not help.</summary>
    Misconfigured,
}

[Flags]
public enum DeviceChangeKinds
{
    None = 0,
    Registered = 1,
    Removed = 2,
    State = 4,
    Conditions = 8,
    HealthBand = 16,
    Link = 32,
    Staleness = 64,
    /// <summary>A cash unit was inserted, removed, replaced, changed status or changed count (see <c>CashUnitComparer</c>).</summary>
    CashUnits = 128,
}
