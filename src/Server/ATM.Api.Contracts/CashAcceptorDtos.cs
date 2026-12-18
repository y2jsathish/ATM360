namespace Atm360.Api.Contracts;

/// <summary>
/// One cash unit of a cash-in module (CIM, device class CashAcceptor) as the agent read it. Everything the agent could not read is null: the server stores
/// null and never substitutes a default. <see cref="CashState"/> uses ref.CashState (0 Unknown, 1 Ok, 2 Low, 3 Empty, 4 High, 5 Full, ...).
/// </summary>
public sealed record CashAcceptorUnitDto(
    string LogicalName,
    int LogicalUnitNumber,
    string? PhysicalUnitId,
    string? UnitType,
    string? Currency,
    int? Denomination,
    int? Count,
    int? Capacity,
    int? LowThreshold,
    int CashState);

/// <summary>
/// POST /api/v1/ingest/cash-units. Additive contract: /ingest/cash (dispensers and recyclers) is unchanged. An agent that does not publish CIM units
/// (Agent 0.3.0) simply never calls this endpoint.
/// </summary>
public sealed class CashAcceptorSnapshotRequest
{
    public string TerminalId { get; set; } = string.Empty;

    /// <summary>Live, Replay or Test (Test only for configured terminals). Missing means Unknown.</summary>
    public string? Source { get; set; }

    public DateTimeOffset ObservedUtc { get; set; }

    public List<CashAcceptorUnitDto> Units { get; set; } = [];
}

public sealed record CashAcceptorSnapshotResult(int Accepted, int Skipped, DateTimeOffset ServerUtc);

/// <summary>A stored CIM cash unit. Count, capacity and percent are null when the agent did not report them.</summary>
public sealed record CashAcceptorUnitView(
    string Device,
    int LogicalUnitNumber,
    string? PhysicalUnitId,
    string UnitType,
    string? Currency,
    int? Denomination,
    int? Count,
    int? Capacity,
    int? LowThreshold,
    decimal? PercentFull,
    string CashState,
    DateTimeOffset ObservedUtc,
    string? Source = null);
