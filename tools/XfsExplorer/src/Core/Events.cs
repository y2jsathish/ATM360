namespace Atm360.XfsExplorer.Core;

public enum ExplorerEventClass
{
    System,
    Service,
    Execute,
    User,
    Diagnostic,
}

/// <summary>One XFS event as the Explorer shows it.</summary>
public sealed record ExplorerEvent(
    long Sequence,
    DateTimeOffset Timestamp,
    string Service,
    DeviceClassId DeviceClass,
    ExplorerEventClass EventClass,
    uint EventCode,
    string EventName,
    string Data,
    Severity Severity,
    int ResultCode);

public enum TraceKind
{
    Connection,
    Status,
    Event,
    RawStructure,
    Error,
    Safety,
    Note,
}

public sealed record TraceEntry(long Sequence, DateTimeOffset Timestamp, TraceKind Kind, string? Service, string Summary, string? Detail);

/// <summary>Event filter. Unset members match everything; Text is a case-insensitive substring over name, service and data.</summary>
public sealed record EventFilter(ExplorerEventClass? Class = null, string? Service = null, Severity? MinSeverity = null, string? Text = null)
{
    public static EventFilter None { get; } = new();

    public bool Matches(ExplorerEvent e) =>
        (Class is null || e.EventClass == Class)
        && (string.IsNullOrEmpty(Service) || string.Equals(e.Service, Service, StringComparison.OrdinalIgnoreCase))
        && (MinSeverity is null || e.Severity >= MinSeverity)
        && (string.IsNullOrEmpty(Text)
            || e.EventName.Contains(Text, StringComparison.OrdinalIgnoreCase) || e.Service.Contains(Text, StringComparison.OrdinalIgnoreCase)
            || e.Data.Contains(Text, StringComparison.OrdinalIgnoreCase));
}
