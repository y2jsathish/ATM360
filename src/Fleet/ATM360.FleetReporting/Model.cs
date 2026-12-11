using Atm360.AssetManagement;

namespace Atm360.FleetReporting;

/// <summary>Options under <c>FleetManagement:Reporting</c>. Off by default.</summary>
public sealed class ReportingOptions
{
    public bool Enabled { get; set; }

    /// <summary>The most rows one report returns. More are cut off and the report says so.</summary>
    public int MaxRows { get; set; } = 100_000;

    /// <summary>The most characters of output kept for one scheduled run.</summary>
    public int MaxOutputChars { get; set; } = 5_000_000;

    /// <summary>The most schedules one bank may have.</summary>
    public int MaxSchedulesPerBank { get; set; } = 50;

    /// <summary>When set, a background job runs due schedules this often. Off (zero) by default.</summary>
    public TimeSpan SchedulerInterval { get; set; } = TimeSpan.Zero;

    public IEnumerable<string> Validate()
    {
        if (MaxRows is < 100 or > 1_000_000)
        {
            yield return "FleetManagement:Reporting:MaxRows must be between 100 and 1000000.";
        }

        if (MaxOutputChars is < 100_000 or > 50_000_000)
        {
            yield return "FleetManagement:Reporting:MaxOutputChars must be between 100000 and 50000000.";
        }

        if (MaxSchedulesPerBank is < 1 or > 500)
        {
            yield return "FleetManagement:Reporting:MaxSchedulesPerBank must be between 1 and 500.";
        }

        if (SchedulerInterval < TimeSpan.Zero || (SchedulerInterval > TimeSpan.Zero && SchedulerInterval < TimeSpan.FromMinutes(1)))
        {
            yield return "FleetManagement:Reporting:SchedulerInterval must be zero (off) or at least 1 minute.";
        }
    }
}

/// <summary>Same values as <c>fleet.ReportRun.Format</c> and <c>fleet.ReportSchedule.Format</c>.</summary>
public enum ReportFormat : byte
{
    Csv = 1,
    Json = 2,
}

public enum RunStatus : byte
{
    Succeeded = 1,
    Failed = 2,
}

/// <summary>What a report is called and which filters it understands (some of bank, region, vendor).</summary>
public sealed record ReportDefinition(string Id, string Title, string Description, IReadOnlyList<string> Filters);

/// <summary>Bank, region and vendor are optional filters. Whatever is asked for, a report only ever shows what the caller's scope allows.</summary>
public sealed record ReportRequest(string ReportId, string? Bank, string? Region, FleetVendor? Vendor);

public sealed record ReportTable(string ReportId, string Title, DateTimeOffset GeneratedUtc, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, bool Truncated, IReadOnlyList<string> Notes);

/// <summary>A report that runs every <see cref="EveryHours"/> hours with a fixed scope. Bank null means every bank and needs an all-bank scope to create. The run reads only what that scope allows.</summary>
public sealed record ReportSchedule
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string ReportId { get; init; }

    public required string Name { get; init; }

    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    public ReportFormat Format { get; init; } = ReportFormat.Csv;

    public required int EveryHours { get; init; }

    public bool Enabled { get; init; } = true;

    public required DateTimeOffset NextDueUtc { get; init; }

    public DateTimeOffset? LastRunUtc { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public long Revision { get; init; } = 1;

    /// <summary>The widest scope this schedule may read.</summary>
    public FleetScope RunScope() => new(
        BankCode is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BankCode },
        RegionCode is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RegionCode },
        Vendor is null ? null : new HashSet<FleetVendor> { Vendor.Value });
}

/// <summary>One report run. The content is kept for scheduled runs only; a manual run keeps its details but not its output.</summary>
public sealed record ReportRun
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public Guid? ScheduleId { get; init; }

    public required string ReportId { get; init; }

    public string? BankCode { get; init; }

    public ReportFormat Format { get; init; }

    public required DateTimeOffset AtUtc { get; init; }

    public required string RequestedBy { get; init; }

    public int Rows { get; init; }

    public int Chars { get; init; }

    public bool Truncated { get; init; }

    public RunStatus Status { get; init; } = RunStatus.Succeeded;

    public string? Error { get; init; }

    public string? Content { get; init; }
}

public sealed record ScheduleQuery(string? BankCode = null, bool? Enabled = null, long AfterSeq = 0, int PageSize = 100);

public sealed record RunQuery(string? BankCode = null, Guid? ScheduleId = null, long AfterSeq = 0, int PageSize = 100);
