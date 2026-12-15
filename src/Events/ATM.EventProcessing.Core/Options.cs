using Atm360.Devices;
using Atm360.Monitoring;

namespace Atm360.EventProcessing;

public enum FilterAction
{
    Include,
    Exclude,
}

/// <summary>A filter rule. All set properties must match (AND); unset ones match anything. Rules are evaluated in order, first match wins.</summary>
public sealed class FilterRule
{
    public required FilterAction Action { get; init; }

    public EventClass? EventClass { get; init; }

    public string? EventType { get; init; }

    public DeviceClass? DeviceClass { get; init; }

    public string? AtmId { get; init; }

    public SeverityLevel? MinSeverity { get; init; }

    public SeverityLevel? MaxSeverity { get; init; }

    public string Name { get; init; } = "unnamed";

    internal bool Matches(AtmEvent e) =>
        (EventClass is null || e.EventClass == EventClass)
        && (EventType is null || string.Equals(e.EventType, EventType, StringComparison.Ordinal))
        && (DeviceClass is null || e.DeviceClass == DeviceClass)
        && (AtmId is null || string.Equals(e.AtmId, AtmId, StringComparison.Ordinal))
        && (MinSeverity is null || e.Severity >= MinSeverity)
        && (MaxSeverity is null || e.Severity <= MaxSeverity);
}

public sealed class EventCatalogEntry
{
    public DeviceClass? DeviceClass { get; init; }

    public required EventClass EventClass { get; init; }

    public required uint RawEventId { get; init; }

    public required string EventType { get; init; }

    public SeverityLevel? Severity { get; init; }
}

public sealed class EventProcessingOptions
{
    /// <summary>Identifies this agent in events that are about the agent itself rather than a device (drops, heartbeat, health).</summary>
    public string AgentId { get; set; } = Environment.MachineName;

    // ---- queue ----
    public int NormalQueueCapacity { get; set; } = 10_000;

    public int CriticalQueueCapacity { get; set; } = 10_000;

    /// <summary>Events at or above this severity use the critical queue, which is never trimmed silently.</summary>
    public SeverityLevel CriticalQueueFrom { get; set; } = SeverityLevel.Minor;

    // ---- deduplication ----
    public TimeSpan DedupWindow { get; set; } = TimeSpan.FromSeconds(2);

    public int DedupCapacity { get; set; } = 10_000;

    /// <summary>Suppressed count at which the summary event is raised to Warning instead of Info.</summary>
    public int StormThreshold { get; set; } = 10;

    // ---- filtering ----
    public List<FilterRule> FilterRules { get; } =
    [
        new FilterRule { Name = "drop-info-user-events", Action = FilterAction.Exclude, EventClass = EventClass.User, MaxSeverity = SeverityLevel.Info },
    ];

    public FilterAction DefaultFilterAction { get; set; } = FilterAction.Include;

    /// <summary>Events at or above this severity can never be excluded by a rule unless <see cref="AllowExcludingHighSeverity"/> is set. A mistaken rule must not be able to hide a fault.</summary>
    public SeverityLevel ProtectedFromSeverity { get; set; } = SeverityLevel.Major;

    public bool AllowExcludingHighSeverity { get; set; }

    // ---- classification ----
    public List<EventCatalogEntry> Catalog { get; } = [];

    // ---- attributes ----
    public HashSet<string> AllowedAttributeKeys { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "detail", "condition", "previous", "current", "link", "state", "reason", "health", "episode",
        "suppressed_count", "window_seconds", "original_type", "raw_event_id", "count", "window_minutes",
        "root_device", "devices", "affected_devices", "dropped_normal", "dropped_critical", "atm_state", "stale", "version",
        "uptime_seconds", "previous_heartbeat_utc", "status", "entries", "pid",
        // CashUnitChanged (Phase 15E): counts and face values only, never transaction or customer data
        "kind", "cash_unit_id", "service_class", "logical_service", "cause", "data_quality", "currency", "denomination", "previous_count", "current_count", "observed_delta", "logical_number", "physical_unit_id", "note_id",
    };

    /// <summary>Attribute keys containing any of these fragments are always dropped, even if allow-listed.</summary>
    public List<string> DeniedKeyFragments { get; } = ["pan", "pin", "track", "cvv", "cvc", "key", "secret", "password", "token", "card"];

    public int MaxAttributeValueLength { get; set; } = 200;

    /// <summary>evt.HardwareEvents.Attributes is NVARCHAR(2000) with an ISJSON check.</summary>
    public int MaxAttributesJsonLength { get; set; } = 2000;

    // ---- correlation ----
    public TimeSpan EpisodeGap { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan CascadeWindow { get; set; } = TimeSpan.FromSeconds(10);

    public SeverityLevel CascadeFromSeverity { get; set; } = SeverityLevel.Major;

    public int RecurrenceThreshold { get; set; } = 3;

    public TimeSpan RecurrenceWindow { get; set; } = TimeSpan.FromHours(1);

    public SeverityLevel RecurrenceFromSeverity { get; set; } = SeverityLevel.Minor;

    // ---- bus ----
    /// <summary>Per-reader buffer for live events while a catch-up replay is still running.</summary>
    public int CatchUpLiveBuffer { get; set; } = 100_000;

    public int ReplayPageSize { get; set; } = 500;

    // ---- processor ----
    public TimeSpan IdleTick { get; set; } = TimeSpan.FromSeconds(1);

    public int MaxBatch { get; set; } = 256;

    public TimeSpan DrainOnStopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan RetentionInterval { get; set; } = TimeSpan.FromMinutes(10);

    // ---- journal ----
    public string? JournalDirectory { get; set; }

    public long JournalSegmentBytes { get; set; } = 16 * 1024 * 1024;

    public TimeSpan JournalRetention { get; set; } = TimeSpan.FromDays(7);

    public long JournalMaxTotalBytes { get; set; } = 1024L * 1024 * 1024;

    public TimeSpan JournalFsyncInterval { get; set; } = TimeSpan.FromSeconds(1);

    public int InMemoryJournalCapacity { get; set; } = 50_000;
}
