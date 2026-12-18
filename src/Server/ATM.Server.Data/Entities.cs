namespace Atm360.Server.Data;

/// <summary>Values of the ref.* tables. The numbers are the stored values (Phase 3 script 01) and match the agent-side enums where the two overlap.</summary>
public static class Ref
{
    public static class AlertState
    {
        public const byte Open = 1, Acknowledged = 2, Suppressed = 3, Resolved = 4, Closed = 5;
    }

    public static class AlertAction
    {
        public const byte Raised = 1, OccurrenceAdded = 2, Escalated = 3, Acknowledged = 4, Suppressed = 5, Unsuppressed = 6, Resolved = 7, Closed = 8, AutoResolved = 9, Reopened = 10, Assigned = 11, Unassigned = 12, Commented = 13;
    }

    public static class Severity
    {
        public const byte Info = 1, Warning = 2, Minor = 3, Major = 4, Critical = 5;
    }

    public static class EventClass
    {
        public const byte Unknown = 0, System = 1, Service = 2, Execute = 3, User = 4, Agent = 5;
    }
}

public sealed class AtmVendor
{
    public int VendorId { get; set; }

    public byte VendorType { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed class Atm
{
    public int AtmId { get; set; }

    public Guid AtmUid { get; set; }

    public string TerminalId { get; set; } = string.Empty;

    public int VendorId { get; set; }

    public string Model { get; set; } = string.Empty;

    public string? Branch { get; set; }

    public string? City { get; set; }

    public string Region { get; set; } = string.Empty;

    public string? Country { get; set; }

    public decimal? Latitude { get; set; }

    public decimal? Longitude { get; set; }

    public byte SiteCriticality { get; set; }

    public string? OperatingSystem { get; set; }

    public string? XfsVersion { get; set; }

    public string? AgentVersion { get; set; }

    public byte Connectivity { get; set; }

    public byte Operational { get; set; }

    public string? StatusReason { get; set; }

    public DateTime StatusSinceUtc { get; set; }

    public DateTime? MaintenanceStartUtc { get; set; }

    public DateTime? MaintenanceEndUtc { get; set; }

    public string? MaintenanceReason { get; set; }

    public bool IsActive { get; set; }

    public AtmVendor Vendor { get; set; } = null!;

    public List<AtmDevice> Devices { get; set; } = [];

    public AtmHealth? Health { get; set; }

    public Heartbeat? Heartbeat { get; set; }
}

public sealed class AtmDevice
{
    public int DeviceId { get; set; }

    public Guid DeviceUid { get; set; }

    public int AtmId { get; set; }

    public byte DeviceClass { get; set; }

    public string LogicalName { get; set; } = string.Empty;

    public string? Manufacturer { get; set; }

    public string? Model { get; set; }

    public string? SerialNumber { get; set; }

    public string? FirmwareVersion { get; set; }

    public bool IsActive { get; set; }

    public DeviceStatus? Status { get; set; }

    public List<CashCassette> Cassettes { get; set; } = [];
}

public sealed class DeviceStatus
{
    public int DeviceId { get; set; }

    public byte State { get; set; }

    public byte Alarm { get; set; }

    public string? VendorDetail { get; set; }

    public int? RawXfsStatusCode { get; set; }

    public byte? PaperState { get; set; }

    public byte? TonerState { get; set; }

    public bool? TamperActive { get; set; }

    public bool? AnyDoorOpen { get; set; }

    public bool? SafeOpen { get; set; }

    public DateTime ObservedUtc { get; set; }

    public DateTime ReceivedUtc { get; set; }
}

public sealed class CashCassette
{
    public int CassetteId { get; set; }

    public int DeviceId { get; set; }

    public short UnitNumber { get; set; }

    public byte CassetteType { get; set; }

    public string? CurrencyCode { get; set; }

    public int? FaceValue { get; set; }

    public int NoteCount { get; set; }

    public int Capacity { get; set; }

    public int LowThreshold { get; set; }

    public int HighThreshold { get; set; }

    public byte CashState { get; set; }

    public bool DataQualityFlag { get; set; }

    public decimal? PercentFull { get; set; }

    public DateTime ObservedUtc { get; set; }
}

public sealed class AtmHealth
{
    public int AtmId { get; set; }

    public byte? OverallScore { get; set; }

    public byte HealthState { get; set; }

    public byte? DeviceScore { get; set; }

    public byte? CashScore { get; set; }

    public byte? NetworkScore { get; set; }

    public byte? ServiceScore { get; set; }

    public byte? OsScore { get; set; }

    public byte? SecurityScore { get; set; }

    public string AlgorithmVersion { get; set; } = string.Empty;

    public DateTime CalculatedUtc { get; set; }
}

public sealed class AtmHealthHistory
{
    public DateTime CalculatedUtc { get; set; }

    public int AtmId { get; set; }

    public byte? OverallScore { get; set; }

    public byte HealthState { get; set; }
}

public sealed class AtmStatusHistory
{
    public long HistoryId { get; set; }

    public int AtmId { get; set; }

    public DateTime ChangedUtc { get; set; }

    public byte PreviousConnectivity { get; set; }

    public byte Connectivity { get; set; }

    public byte PreviousOperational { get; set; }

    public byte Operational { get; set; }

    public string? Reason { get; set; }
}

public sealed class DashboardSession
{
    public string NodeName { get; set; } = string.Empty;

    public string ConnectionId { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public DateTime ConnectedUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public int GroupCount { get; set; }
}

public sealed class CashLevelHistory
{
    public DateTime ObservedUtc { get; set; }

    public int CassetteId { get; set; }

    public int AtmId { get; set; }

    public int NoteCount { get; set; }

    public int Capacity { get; set; }

    public byte CashState { get; set; }

    public bool Replenished { get; set; }
}

public sealed class Heartbeat
{
    public int AtmId { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public long LastAgentSequence { get; set; }

    public int? BufferedEventCount { get; set; }

    public int? ClockOffsetMs { get; set; }
}

public sealed class HostTelemetry
{
    public int AtmId { get; set; }

    public DateTime CapturedUtc { get; set; }

    public DateTime ReceivedUtc { get; set; }

    public byte? CpuPercent { get; set; }

    public byte? MemoryAvailPercent { get; set; }

    public byte? MinDiskFreePercent { get; set; }

    public short? NetworkAdaptersUp { get; set; }

    public bool? PendingReboot { get; set; }

    public string? BiosVendor { get; set; }

    public string? BiosVersion { get; set; }

    public string? XfsManagerVersion { get; set; }

    public string? AmtVersion { get; set; }

    public string? AmtProvisioning { get; set; }

    public string? OsName { get; set; }

    public string SnapshotJson { get; set; } = "{}";
}

public sealed class HardwareEvent
{
    public DateTime OccurredUtc { get; set; }

    public int AtmId { get; set; }

    public long AgentSequence { get; set; }

    public Guid EventId { get; set; }

    public int? DeviceId { get; set; }

    public byte VendorType { get; set; }

    public byte EventClass { get; set; }

    public string EventType { get; set; } = string.Empty;

    public byte Severity { get; set; }

    public byte? DeviceState { get; set; }

    public DateTime DeviceTimeUtc { get; set; }

    public DateTime ReceivedUtc { get; set; }

    public bool Replayed { get; set; }

    public string? CorrelationKey { get; set; }

    public string? Attributes { get; set; }
}

public sealed class Alert
{
    public long AlertId { get; set; }

    public Guid AlertUid { get; set; }

    public int AtmId { get; set; }

    public int? DeviceId { get; set; }

    public string AlertType { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public byte Severity { get; set; }

    public byte State { get; set; }

    public string? CorrelationKey { get; set; }

    public int OccurrenceCount { get; set; }

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public DateTime? AcknowledgedUtc { get; set; }

    public string? AcknowledgedBy { get; set; }

    public DateTime? SuppressedUntilUtc { get; set; }

    public DateTime? ResolvedUtc { get; set; }

    public string? ResolutionReason { get; set; }

    public byte[] RowVer { get; set; } = [];

    public Atm Atm { get; set; } = null!;

    public AtmDevice? Device { get; set; }

    public List<AlertHistoryEntry> History { get; set; } = [];
}

/// <summary>An investigation comment or resolution note on an alert (alr.AlertComments, db/33_AlertWorkflow.sql). Not linked to <see cref="Alert"/> by a foreign key on purpose.</summary>
public sealed class AlertComment
{
    public long CommentId { get; set; }

    public long AlertId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public string Author { get; set; } = string.Empty;

    public string Kind { get; set; } = "Comment";

    public string Body { get; set; } = string.Empty;
}

public sealed class AlertHistoryEntry
{
    public long AlertId { get; set; }

    public long HistoryId { get; set; }

    public DateTime AtUtc { get; set; }

    public byte Action { get; set; }

    public string Actor { get; set; } = string.Empty;

    public byte? FromState { get; set; }

    public byte ToState { get; set; }

    public string? Notes { get; set; }
}

/// <summary>Keyless projection of core.vw_AtmCurrentState.</summary>
public sealed class AtmCurrentState
{
    public int AtmId { get; set; }

    public Guid AtmUid { get; set; }

    public string TerminalId { get; set; } = string.Empty;

    public byte VendorType { get; set; }

    public string VendorName { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string? Branch { get; set; }

    public string? City { get; set; }

    public string Region { get; set; } = string.Empty;

    public byte SiteCriticality { get; set; }

    public byte Connectivity { get; set; }

    public byte Operational { get; set; }

    public DateTime StatusSinceUtc { get; set; }

    public bool InMaintenance { get; set; }

    public byte? OverallScore { get; set; }

    public byte? HealthState { get; set; }

    public DateTime? HealthCalculatedUtc { get; set; }

    public DateTime? LastSeenUtc { get; set; }

    public int? BufferedEventCount { get; set; }
}

/// <summary>Keyless projection of core.vw_CashAttention.</summary>
public sealed class CashAttentionRow
{
    public int AtmId { get; set; }

    public string TerminalId { get; set; } = string.Empty;

    public string Region { get; set; } = string.Empty;

    public int DeviceId { get; set; }

    public string LogicalName { get; set; } = string.Empty;

    public int CassetteId { get; set; }

    public short UnitNumber { get; set; }

    public byte CassetteType { get; set; }

    public string? CurrencyCode { get; set; }

    public int? FaceValue { get; set; }

    public int NoteCount { get; set; }

    public int Capacity { get; set; }

    public decimal? PercentFull { get; set; }

    public byte CashState { get; set; }

    public bool DataQualityFlag { get; set; }

    public DateTime ObservedUtc { get; set; }
}

/// <summary>evt.QuarantinedEvents: events rejected by ingestion validation. Metadata only; the payload is never stored. Read-only for the API.</summary>
public sealed class QuarantinedEvent
{
    public long QuarantineId { get; set; }

    public DateTime ReceivedUtc { get; set; }

    public int? AtmId { get; set; }

    public Guid? EventId { get; set; }

    public string ReasonCode { get; set; } = string.Empty;

    public string? Details { get; set; }

    public int? PayloadLength { get; set; }
}
