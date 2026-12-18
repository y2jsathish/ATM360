namespace Atm360.Api.Contracts;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public sealed record CursorPage<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record AtmSummaryDto(
    string TerminalId,
    string Vendor,
    string Model,
    string? Branch,
    string? City,
    string Region,
    string SiteCriticality,
    string Connectivity,
    string Operational,
    DateTimeOffset StatusSinceUtc,
    bool InMaintenance,
    int? HealthScore,
    string? HealthState,
    DateTimeOffset? LastSeenUtc,
    int? BufferedEventCount,
    int? ActiveAlerts = null,
    DateTimeOffset? LastEventUtc = null);

public sealed record DeviceStatusDto(string State, string Alarm, string? VendorDetail, int? RawXfsStatusCode, string? PaperState, bool? TamperActive, bool? AnyDoorOpen, bool? SafeOpen, DateTimeOffset ObservedUtc);

public sealed record CassetteDto(int UnitNumber, string CassetteType, string? Currency, int? FaceValue, int NoteCount, int Capacity, int LowThreshold, int HighThreshold, decimal? PercentFull, string CashState, bool DataQualityFlag, DateTimeOffset ObservedUtc, string? Source = null);

public sealed record DeviceDto(string LogicalName, string DeviceClass, string? Manufacturer, string? Model, string? SerialNumber, string? FirmwareVersion, DeviceStatusDto? Status, IReadOnlyList<CassetteDto> Cassettes);

public sealed record HealthDto(int? Overall, string State, int? Device, int? Cash, int? Network, int? Service, int? Os, int? Security, string AlgorithmVersion, DateTimeOffset CalculatedUtc);

public sealed record AtmDetailDto(
    AtmSummaryDto Summary,
    string? Country,
    decimal? Latitude,
    decimal? Longitude,
    string? OperatingSystem,
    string? XfsVersion,
    string? AgentVersion,
    string? StatusReason,
    HealthDto? Health,
    IReadOnlyList<DeviceDto> Devices,
    DateTimeOffset? MaintenanceStartUtc,
    DateTimeOffset? MaintenanceEndUtc,
    string? MaintenanceReason);

public sealed record EventDto(
    Guid EventId,
    string TerminalId,
    string? Device,
    string? DeviceClass,
    string Vendor,
    string EventClass,
    string EventType,
    string Severity,
    string? DeviceState,
    DateTimeOffset OccurredUtc,
    long Sequence,
    bool Replayed,
    string? CorrelationKey,
    string? Attributes);

public sealed record HealthPointDto(DateTimeOffset CalculatedUtc, int? Overall, string State);

public sealed record CashAttentionDto(string TerminalId, string Region, string Device, int UnitNumber, string CassetteType, string? Currency, int? FaceValue, int NoteCount, int Capacity, decimal? PercentFull, string CashState, bool DataQualityFlag, DateTimeOffset ObservedUtc, string? Source = null);

public sealed record FleetCount(string Name, int Count);

/// <summary>One change of an ATM's connectivity or operational state, from the status history.</summary>
public sealed record StatusChangeDto(DateTimeOffset ChangedUtc, string PreviousConnectivity, string Connectivity, string PreviousOperational, string Operational, string? Reason);

/// <summary>Pushed on the dashboard hub as "AtmStatusChanged" when the status projection engine commits a transition.</summary>
public sealed record AtmStatusChangedDto(string TerminalId, string Region, string PreviousConnectivity, string Connectivity, string PreviousOperational, string Operational, string? Reason, string? Health, DateTimeOffset AtUtc);

public sealed record FleetSummaryDto(
    int TotalAtms,
    IReadOnlyList<FleetCount> ByOperational,
    IReadOnlyList<FleetCount> ByConnectivity,
    IReadOnlyList<FleetCount> ByHealth,
    IReadOnlyList<FleetCount> ByRegion,
    IReadOnlyList<FleetCount> ByVendor,
    int OpenAlerts,
    int CriticalOpenAlerts,
    int InMaintenance,
    DateTimeOffset GeneratedUtc,
    IReadOnlyList<FleetCount>? AlertsBySeverity = null);

/// <summary>Source is Live, Replay, Test or Unknown (not recorded); null when the API did not or could not say (database change not applied).</summary>
public sealed record CashPointDto(DateTimeOffset ObservedUtc, int CassetteId, int NoteCount, int Capacity, string CashState, bool Replenished, string? Source = null);

public sealed record AlertHistoryDto(DateTimeOffset AtUtc, string Action, string Actor, string? FromState, string ToState, string? Notes);

public sealed record AlertDto(
    Guid AlertId,
    string TerminalId,
    string? Device,
    string AlertType,
    string Title,
    string Severity,
    string State,
    string? CorrelationKey,
    int OccurrenceCount,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    DateTimeOffset? AcknowledgedUtc,
    string? AcknowledgedBy,
    DateTimeOffset? SuppressedUntilUtc,
    DateTimeOffset? ResolvedUtc,
    string? ResolutionReason,
    string ETag,
    string? AssignedTo = null,
    DateTimeOffset? AssignedUtc = null,
    int? AgeMinutes = null);

public sealed record AlertDetailDto(AlertDto Alert, IReadOnlyList<AlertHistoryDto> History);

public sealed record AcknowledgeRequest(string? Note);

/// <summary>Assignee is the user name to assign to, or null to clear the assignment (G-05).</summary>
public sealed record AssignRequest(string? Assignee);

public sealed record AlertCommentDto(long CommentId, DateTimeOffset CreatedUtc, string Author, string Kind, string Body);

/// <summary>Kind is Comment (default) or ResolutionNote (only on a resolved alert).</summary>
public sealed record AddCommentRequest(string Body, string? Kind = null);

public sealed record SuppressRequest(DateTimeOffset Until, string Reason);

public sealed record ResolveRequest(string Reason);

public sealed record ReopenRequest(string? Note);

public sealed record ReferenceDto(IReadOnlyDictionary<string, IReadOnlyDictionary<byte, string>> Tables);

// ---- agent ingestion ----

public sealed class IngestEventDto
{
    public Guid EventId { get; set; }

    public long Sequence { get; set; }

    public DateTimeOffset OccurredUtc { get; set; }

    public string? DeviceId { get; set; }

    public string? DeviceClass { get; set; }

    public int EventClass { get; set; }

    public string EventType { get; set; } = string.Empty;

    public int Severity { get; set; }

    public int? DeviceState { get; set; }

    public DateTimeOffset? DeviceTimeUtc { get; set; }

    public bool IsReplay { get; set; }

    public string? CorrelationKey { get; set; }

    public Dictionary<string, string>? Attributes { get; set; }
}

public sealed class IngestEventsRequest
{
    public string TerminalId { get; set; } = string.Empty;

    public List<IngestEventDto> Events { get; set; } = [];
}

public sealed record IngestEventsResult(int Accepted, int Duplicates, int Quarantined, long LastAcceptedSequence);

/// <summary>Returned to the agent so it can measure its clock offset to millisecond precision (an HTTP Date header has one-second resolution).</summary>
public sealed record HeartbeatResult(DateTimeOffset ServerUtc);

public sealed class HeartbeatRequest
{
    public string TerminalId { get; set; } = string.Empty;

    public long Sequence { get; set; }

    public Guid? SessionId { get; set; }

    public long? UptimeSeconds { get; set; }

    public int? BufferedEventCount { get; set; }

    public int? ClockOffsetMs { get; set; }
}

/// <summary>Dashboard connections per node, as last reported by each node.</summary>
public sealed record NodePresenceDto(string Node, int Connections, int Users, DateTimeOffset OldestConnectionUtc, DateTimeOffset LastReportUtc);

public sealed record PresenceDto(int TotalConnections, int TotalUsers, IReadOnlyList<NodePresenceDto> Nodes, IReadOnlyList<string> Users);
