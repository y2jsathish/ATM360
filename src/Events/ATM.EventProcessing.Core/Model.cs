using Atm360.Devices;
using Atm360.Monitoring;

namespace Atm360.EventProcessing;

/// <summary>Phase 2 / Phase 3 event class (ref.EventClass). Raw hardware events are System, Service, Execute or User; everything ATM360 itself concludes is Agent.</summary>
public enum EventClass
{
    Unknown = 0,
    System = 1,
    Service = 2,
    Execute = 3,
    User = 4,
    Agent = 5,
}

/// <summary>Canonical event type names (evt.HardwareEvents.EventType, at most 64 characters).</summary>
public static class EventTypes
{
    public const string DeviceStatusChanged = "DeviceStatusChanged";
    public const string HardwareError = "HardwareError";
    public const string SoftwareError = "SoftwareError";
    public const string UserError = "UserError";
    public const string VersionError = "VersionError";
    public const string FraudAttempt = "FraudAttempt";
    public const string LockRequested = "LockRequested";
    public const string ApplicationDisconnected = "ApplicationDisconnected";
    public const string MessageUndeliverable = "MessageUndeliverable";
    public const string SystemEvent = "SystemEvent";
    public const string ServiceEvent = "ServiceEvent";
    public const string UserEvent = "UserEvent";
    public const string ExecuteEvent = "ExecuteEvent";
    public const string LinkDiagnostic = "LinkDiagnostic";
    public const string ConditionRaised = "ConditionRaised";
    public const string ConditionCleared = "ConditionCleared";
    public const string LinkChanged = "LinkChanged";
    public const string HealthBandChanged = "HealthBandChanged";
    public const string AtmStateChanged = "AtmStateChanged";

    /// <summary>An observed cash-unit change (count, status, insert, remove, replace). Carries the counter delta and an explicit Undetermined cause.</summary>
    public const string CashUnitChanged = "CashUnitChanged";

    // produced by the agent host (Phase 8)
    public const string AgentStarted = "AgentStarted";
    public const string AgentStopping = "AgentStopping";
    public const string AgentHeartbeat = "AgentHeartbeat";
    public const string UncleanShutdownDetected = "UncleanShutdownDetected";
    public const string AgentHealthChanged = "AgentHealthChanged";

    // produced by the pipeline itself
    public const string EventsSuppressed = "EventsSuppressed";
    public const string EventsDropped = "EventsDropped";
    public const string CascadeDetected = "CascadeDetected";
    public const string RecurringFault = "RecurringFault";

    /// <summary>Events the pipeline produces about other events. They are never deduplicated, never correlated again and never counted as faults.</summary>
    public static bool IsMeta(string type) => type is EventsSuppressed or EventsDropped or CascadeDetected or RecurringFault;
}

/// <summary>
/// One business event. Shaped to fit evt.HardwareEvents (Phase 3): the clustered key is (OccurredUtc, AtmId, Sequence), where Sequence is
/// the agent sequence assigned by the journal and EventId is the stable identity used for idempotent writes and replay.
/// </summary>
public sealed record AtmEvent
{
    public required Guid EventId { get; init; }

    public required string AtmId { get; init; }

    public string? DeviceId { get; init; }

    public DeviceClass? DeviceClass { get; init; }

    public VendorType Vendor { get; init; }

    public required EventClass EventClass { get; init; }

    public required string EventType { get; init; }

    public required SeverityLevel Severity { get; init; }

    /// <summary>Our clock when the event was accepted. Immutable; never rewritten (Phase 3 decision 3).</summary>
    public required DateTimeOffset OccurredUtc { get; init; }

    public uint? RawEventId { get; init; }

    public DeviceState? DeviceState { get; init; }

    /// <summary>The service provider's timestamp, ATM local time, unconverted (converting needs the ATM's time zone).</summary>
    public DateTime? DeviceTimeLocal { get; init; }

    /// <summary>Allow-listed, size-limited, card-data-free key/value details (evt.HardwareEvents.Attributes).</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = EmptyAttributes.Instance;

    /// <summary>Groups related events (at most 64 characters). Null when the event belongs to no episode.</summary>
    public string? CorrelationKey { get; init; }

    /// <summary>For events that are consequences of another event in a cascade, the event that started it.</summary>
    public Guid? RootEventId { get; init; }

    /// <summary>True when this copy was read back from the journal rather than produced live.</summary>
    public bool IsReplay { get; init; }

    /// <summary>Assigned by the journal when the event is accepted for publication; 0 before that. Strictly increasing, gap free.</summary>
    public long Sequence { get; init; }

    /// <summary>1 to 5, as stored in evt.HardwareEvents.Severity.</summary>
    public int SeverityValue => (int)Severity + 1;

    public string? Attribute(string key) => Attributes.TryGetValue(key, out var v) ? v : null;
}

internal static class EmptyAttributes
{
    public static readonly IReadOnlyDictionary<string, string> Instance = new Dictionary<string, string>(0);
}

/// <summary>Which events a subscriber or a replay wants.</summary>
public sealed record EventSubscriptionFilter
{
    public static EventSubscriptionFilter Any { get; } = new();

    public string? AtmId { get; init; }

    public string? DeviceId { get; init; }

    public IReadOnlySet<EventClass>? Classes { get; init; }

    public IReadOnlySet<string>? EventTypes { get; init; }

    public SeverityLevel MinSeverity { get; init; } = SeverityLevel.Info;

    public bool Matches(AtmEvent e) =>
        (AtmId is null || string.Equals(e.AtmId, AtmId, StringComparison.Ordinal))
        && (DeviceId is null || string.Equals(e.DeviceId, DeviceId, StringComparison.Ordinal))
        && (Classes is null || Classes.Contains(e.EventClass))
        && (EventTypes is null || EventTypes.Contains(e.EventType))
        && e.Severity >= MinSeverity;
}
