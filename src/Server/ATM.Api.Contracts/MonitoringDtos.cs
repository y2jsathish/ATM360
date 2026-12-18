namespace Atm360.Api.Contracts;

/// <summary>
/// One hardware device of one ATM in the fleet-wide device list (GET /api/v1/devices). State and Alarm are separate values on purpose:
/// a device can be Online and still carry a raised alarm. RawXfsStatusCode and VendorDetail are passed through exactly as the agent reported them.
/// </summary>
public sealed record DeviceRowDto(
    string TerminalId,
    string Vendor,
    string Region,
    string? Branch,
    string? City,
    string Device,
    string DeviceClass,
    string? State,
    string? Alarm,
    string? VendorDetail,
    int? RawXfsStatusCode,
    DateTimeOffset? ObservedUtc,
    DateTimeOffset? ReceivedUtc,
    int ActiveAlerts,
    string? HighestAlertSeverity);

/// <summary>
/// A row of evt.QuarantinedEvents. The table stores metadata only, by design (no payload), so the device name, event type and original event time are not
/// available and are not invented. Details is the validation message the ingest service wrote. Quarantine is read-only; nothing is replayed or deleted.
/// </summary>
public sealed record QuarantineItemDto(
    long QuarantineId,
    string? TerminalId,
    Guid? EventId,
    string ReasonCode,
    string? Details,
    DateTimeOffset ReceivedUtc,
    int? PayloadLength,
    string Status);

public sealed record QuarantinePageDto(IReadOnlyList<QuarantineItemDto> Items, int Total, int Page, int PageSize, IReadOnlyList<FleetCount> ReasonCounts);

/// <summary>Pushed on the dashboard hub as "HeartbeatSeen" when the API accepts an agent heartbeat. Carries the minimum: who and when.</summary>
public sealed record HeartbeatSeenDto(string TerminalId, string Region, DateTimeOffset SeenUtc, long Sequence);

/// <summary>Pushed as "HealthChanged" when the server-side health scorer stores a new score or state. The browser never recomputes health.</summary>
public sealed record HealthChangedDto(string TerminalId, string Region, int? Score, string State, string? PreviousState, string AlgorithmVersion, DateTimeOffset CalculatedUtc);
