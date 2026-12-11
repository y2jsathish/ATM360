using Atm360.AssetManagement;

namespace Atm360.CapacityPlanning;

/// <summary>Options under <c>FleetManagement:Capacity</c>. Off by default. Covers fleet health (18K) and capacity planning (18L).</summary>
public sealed class CapacityOptions
{
    public bool Enabled { get; set; }

    /// <summary>The most assets one report reads. More are reported as truncated.</summary>
    public int MaxAssets { get; set; } = 150_000;

    /// <summary>An operational asset is due for refresh this many years after it was commissioned (or received), or at its model's end of support if that comes first.</summary>
    public int RefreshAgeYears { get; set; } = 7;

    public int ForecastQuarters { get; set; } = 8;

    /// <summary>Complete past months used for the average growth.</summary>
    public int GrowthMonths { get; set; } = 6;

    /// <summary>When set, a background job saves a health snapshot per bank this often. Off (zero) by default.</summary>
    public TimeSpan SnapshotInterval { get; set; } = TimeSpan.Zero;

    public IEnumerable<string> Validate()
    {
        if (MaxAssets is < 100 or > 500_000)
        {
            yield return "FleetManagement:Capacity:MaxAssets must be between 100 and 500000.";
        }

        if (RefreshAgeYears is < 1 or > 20)
        {
            yield return "FleetManagement:Capacity:RefreshAgeYears must be between 1 and 20.";
        }

        if (ForecastQuarters is < 1 or > 20)
        {
            yield return "FleetManagement:Capacity:ForecastQuarters must be between 1 and 20.";
        }

        if (GrowthMonths is < 3 or > 36)
        {
            yield return "FleetManagement:Capacity:GrowthMonths must be between 3 and 36.";
        }

        if (SnapshotInterval < TimeSpan.Zero || (SnapshotInterval > TimeSpan.Zero && SnapshotInterval < TimeSpan.FromMinutes(5)))
        {
            yield return "FleetManagement:Capacity:SnapshotInterval must be zero (off) or at least 5 minutes.";
        }
    }
}

/// <summary>Same values as <c>ref.ConnectivityState</c>, which the Status Projection writes to core.ATM.</summary>
public enum LiveConnectivity : byte
{
    Unknown = 0,
    Connected = 1,
    Silent = 2,
    Disconnected = 3,
}

/// <summary>Same values as <c>ref.OperationalState</c>.</summary>
public enum LiveOperational : byte
{
    Unknown = 0,
    InService = 1,
    Degraded = 2,
    OutOfService = 3,
    Maintenance = 4,
}

/// <summary>The stored status of one terminal, as the Status Projection last wrote it. This project reads it and never recomputes it.</summary>
public sealed record TerminalStatus(string TerminalId, LiveConnectivity Connectivity, LiveOperational Operational, DateTimeOffset SinceUtc);

public enum HealthClass
{
    /// <summary>The asset has a terminal id but no status row.</summary>
    NoStatus = 0,
    Unknown,
    InService,
    Degraded,
    OutOfService,
    Disconnected,
    Silent,
    Maintenance,
}

/// <summary>Counts for a group of operational assets (Active or Maintenance). Availability is (in service + degraded) over those plus out of service, disconnected and silent; maintenance, unknown and no-status are left out, and it is null when nothing is left.</summary>
public sealed record HealthCounts(int Assets, int InService, int Degraded, int OutOfService, int Disconnected, int Silent, int Maintenance, int Unknown, int NoStatus, int Unlinked, double? Availability);

public sealed record HealthGroup(string Key, HealthCounts Counts);

public sealed record Outage(Guid AssetId, string TerminalId, string BankCode, string RegionCode, HealthClass Class, DateTimeOffset SinceUtc, double Hours);

public sealed record FleetHealthReport(DateTimeOffset AtUtc, bool Truncated, HealthCounts Total, IReadOnlyList<HealthGroup> ByBank, IReadOnlyList<HealthGroup> ByRegion, IReadOnlyList<HealthGroup> ByVendor, IReadOnlyList<Outage> LongestOutages);

/// <summary>A saved health roll-up for one bank, so a trend can be shown.</summary>
public sealed record HealthSnapshot(Guid Id, long Seq, DateTimeOffset AtUtc, string BankCode, bool Truncated, HealthCounts Counts, string TakenBy);

/// <summary>How many units a bank intends to refresh in one quarter. Compared with the forecast to show the gap.</summary>
public sealed record RefreshPlan
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string BankCode { get; init; }

    public required int Year { get; init; }

    public required int Quarter { get; init; }

    public required int Units { get; init; }

    public string? Note { get; init; }

    public required string UpdatedBy { get; init; }

    public required DateTimeOffset UpdatedUtc { get; init; }

    public long Revision { get; init; } = 1;
}

public sealed record GrowthPoint(string Month, int Added, int Removed);

public sealed record GrowthProjection(string Month, int ExpectedAssets);

public sealed record GrowthForecast(int CurrentAssets, IReadOnlyList<GrowthPoint> History, double AverageAddedPerMonth, double AverageRemovedPerMonth, IReadOnlyList<GrowthProjection> Projection);

/// <summary>Assets that fall due for refresh in a period. Period is "Overdue" or a quarter such as "2027-Q2". Gap is due minus planned, so a positive number is unplanned.</summary>
public sealed record RefreshRow(string Period, string BankCode, int Due, int DueByAge, int DueByEndOfSupport, int Planned, int Gap);

public sealed record RefreshForecast(DateTimeOffset AtUtc, int RefreshAgeYears, int LiveAssets, int Overdue, IReadOnlyList<RefreshRow> Rows);
