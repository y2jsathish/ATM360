namespace Atm360.Api.Contracts;

/// <summary>One cash unit as the agent reads it from a dispenser or recycler. Numbers are the same enums as ref.CassetteType, ref.CashState and ref.DeviceClass.</summary>
public sealed record CashUnitReportDto(
    int DeviceClass,
    string LogicalName,
    int UnitNumber,
    int CassetteType,
    string? Currency,
    long FaceValue,
    int Count,
    int Capacity,
    int LowThreshold,
    int HighThreshold,
    int CashState);

public sealed class CashLevelReportRequest
{
    public string TerminalId { get; set; } = string.Empty;

    /// <summary>Where the values came from: Live, Replay or Test (Test only for terminals the server is configured to accept it from). Missing means Unknown.</summary>
    public string? Source { get; set; }

    public DateTimeOffset ObservedUtc { get; set; }

    public List<CashUnitReportDto> Units { get; set; } = [];
}

public sealed record CashLevelReportResult(int Accepted, int Skipped, DateTimeOffset ServerUtc);

/// <summary>The forecast for one cassette. A missing date means there is no estimate; <see cref="Basis"/> says why.</summary>
public sealed record CassetteForecastDto(
    string Device,
    int UnitNumber,
    string? Currency,
    long FaceValue,
    int Count,
    int Capacity,
    int LowThreshold,
    string Status,
    string Confidence,
    double? NotesPerHour,
    DateTimeOffset? LowAt,
    DateTimeOffset? EmptyAt,
    DateTimeOffset? EarliestEmptyAt,
    DateTimeOffset? LatestEmptyAt,
    int Samples,
    bool WeekdayPattern,
    string Basis,
    CapacityAdviceDto? Advice);

public sealed record CapacityAdviceDto(double NotesPerDay, double? DemandPerDay, double DaysOfCoverWhenFull, double DaysOfCoverNow, int NotesForTargetCover, int NotesToLoad, bool Undersized, string Advice);

public sealed record PaperForecastDto(string Status, string Confidence, DateTimeOffset? NextLowAt, double? MedianDaysBetween, int Cycles, string Basis);

public sealed record FailureRiskDto(int Score, string Band, IReadOnlyList<string> Reasons);

public sealed record AtmForecastDto(
    string TerminalId,
    DateTimeOffset GeneratedUtc,
    IReadOnlyList<CassetteForecastDto> Cassettes,
    PaperForecastDto Paper,
    FailureRiskDto Risk);

public sealed record CashOutlookItemDto(
    string TerminalId,
    string? Branch,
    string Region,
    string Device,
    int UnitNumber,
    string? Currency,
    int Count,
    int LowThreshold,
    string Status,
    string Confidence,
    DateTimeOffset? LowAt,
    DateTimeOffset? EmptyAt);

public sealed record CashOutlookDto(DateTimeOffset GeneratedUtc, int HorizonHours, int CassettesEvaluated, int CassettesWithoutForecast, bool Truncated, IReadOnlyList<CashOutlookItemDto> Items);

public sealed record ReliabilityGroupDto(
    string Group,
    int Atms,
    int Failures,
    int OpenFailures,
    double? AvailabilityPercent,
    double? MtbfHours,
    double? MttrMinutes,
    double? MedianRepairMinutes,
    double? P90RepairMinutes,
    double DowntimeMinutes);

public sealed record ReliabilityDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc, string GroupBy, ReliabilityGroupDto Overall, IReadOnlyList<ReliabilityGroupDto> Groups, string Notes);

public sealed record RecurringFaultDto(
    string TerminalId,
    string? Branch,
    string Region,
    string AlertType,
    string? Device,
    int Count,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt,
    double MedianGapHours,
    double MeanRepairMinutes,
    string Trend);

public sealed record RecurringFaultsDto(DateTimeOffset GeneratedUtc, int Days, int MinCount, bool Truncated, IReadOnlyList<RecurringFaultDto> Items);

public sealed record CapacityItemDto(
    string TerminalId,
    string? Branch,
    string Region,
    string Device,
    int UnitNumber,
    string? Currency,
    long FaceValue,
    int Capacity,
    int Count,
    CapacityAdviceDto Advice);

public sealed record CapacityGroupDto(string Region, string? Currency, int Cassettes, double NotesPerDay, double? DemandPerDay);

public sealed record CapacityPlanDto(DateTimeOffset GeneratedUtc, double TargetCoverDays, int CassettesEvaluated, int CassettesWithoutForecast, IReadOnlyList<CapacityGroupDto> DemandByRegion, IReadOnlyList<CapacityItemDto> Undersized);

/// <summary>
/// One sampled instant of the fleet connectivity trend. Counts are ATMs in each connectivity state at <see cref="AtUtc"/>. NoHistory counts ATMs whose state at that
/// instant cannot be known from stored history (for example, it was registered later); they are never counted as Connected.
/// </summary>
public sealed record FleetTrendPointDto(DateTimeOffset AtUtc, int Connected, int Silent, int Disconnected, int Unknown, int NoHistory);

public sealed record FleetTrendDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc, string Bucket, int Atms, IReadOnlyList<FleetTrendPointDto> Points, string Notes);

/// <summary>Alerts that started in one bucket, by severity. Bucket start is inclusive, end exclusive, in UTC.</summary>
public sealed record FaultTrendPointDto(DateTimeOffset BucketStartUtc, int Total, IReadOnlyList<FleetCount> BySeverity);

public sealed record FaultTrendDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc, string Bucket, int Total, IReadOnlyList<FaultTrendPointDto> Points, IReadOnlyList<FleetCount> ByType, string Notes);
