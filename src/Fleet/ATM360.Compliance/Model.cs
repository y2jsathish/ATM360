using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;

namespace Atm360.Compliance;

/// <summary>Options under <c>FleetManagement:Compliance</c>. Off by default. Covers compliance (18J) and vendor management (18M).</summary>
public sealed class ComplianceOptions
{
    public bool Enabled { get; set; }

    /// <summary>An operational asset whose inventory was last reported longer ago than this fails INV-001.</summary>
    public int InventoryStaleDays { get; set; } = 7;

    public int WarrantyWarningDays { get; set; } = 60;

    public int LeaseWarningDays { get; set; } = 90;

    /// <summary>The most assets one evaluation reads. More are reported as truncated.</summary>
    public int MaxAssets { get; set; } = 5000;

    public int MaxExceptionDays { get; set; } = 180;

    /// <summary>When set, a background job saves a compliance snapshot per bank this often. Off (zero) by default.</summary>
    public TimeSpan SnapshotInterval { get; set; } = TimeSpan.Zero;

    public IEnumerable<string> Validate()
    {
        if (InventoryStaleDays is < 1 or > 90)
        {
            yield return "FleetManagement:Compliance:InventoryStaleDays must be between 1 and 90.";
        }

        if (WarrantyWarningDays is < 1 or > 365 || LeaseWarningDays is < 1 or > 365)
        {
            yield return "FleetManagement:Compliance:WarrantyWarningDays and LeaseWarningDays must be between 1 and 365.";
        }

        if (MaxAssets is < 100 or > 20000)
        {
            yield return "FleetManagement:Compliance:MaxAssets must be between 100 and 20000.";
        }

        if (MaxExceptionDays is < 1 or > 365)
        {
            yield return "FleetManagement:Compliance:MaxExceptionDays must be between 1 and 365.";
        }

        if (SnapshotInterval != TimeSpan.Zero && SnapshotInterval < TimeSpan.FromMinutes(15))
        {
            yield return "FleetManagement:Compliance:SnapshotInterval must be zero (off) or at least 15 minutes.";
        }
    }
}

public enum FindingSeverity : byte
{
    Info = 1,
    Warning = 2,
    Major = 3,
    Critical = 4,
}

public sealed record ControlDefinition(string Id, string Title, FindingSeverity Severity, string Description);

/// <summary>A control an asset fails, with what was found.</summary>
public sealed record Finding(Guid AssetId, string ControlId, FindingSeverity Severity, string Detail);

public enum ModelSupport
{
    Unknown,
    Supported,
    EndOfSale,
    EndOfSupport,
}

/// <summary>Everything the engine needs to judge one asset. The source fills it from the other fleet modules.</summary>
public sealed record ComplianceInput(Asset Asset, IReadOnlyList<HardwareComponentRecord> Hardware, IReadOnlyList<SoftwareRecord> Software, IReadOnlyList<DriftResult> Drift, IReadOnlyList<FirmwareFinding> Firmware,
    IReadOnlyList<(CertificateRecord Cert, CertificateAssessment Assessment)> Certificates, ModelSupport Support);

public enum ControlResult
{
    Passed,
    Failed,
    Waived,
}

public sealed record ControlSummary(ControlDefinition Control, bool Assessed, int Passed, int Failed, int Waived);

public sealed record ComplianceReport(DateTimeOffset AtUtc, int AssetsChecked, bool Truncated, IReadOnlyList<ControlSummary> Controls, double? Score, IReadOnlyList<Finding> Findings, IReadOnlyDictionary<string, double?> ScoreByBank);

/// <summary>What one batch of assets looks like to the engine, and which controls had data behind them.</summary>
public sealed record ComplianceBatch(IReadOnlyList<ComplianceInput> Inputs, bool Truncated, IReadOnlySet<string> Assessable);

public enum ExceptionState : byte
{
    Pending = 1,
    Approved = 2,
    Rejected = 3,
    Revoked = 4,
}

/// <summary>A time-limited waiver of one control for one asset. Approved by someone other than the requester. It hides a failure from the score; it does not hide it from the record.</summary>
public sealed record ComplianceException
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string ControlId { get; init; }

    public required Guid AssetId { get; init; }

    public required string BankCode { get; init; }

    public required string RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    public required string Reason { get; init; }

    public required DateTimeOffset ExpiresUtc { get; init; }

    public ExceptionState State { get; init; } = ExceptionState.Pending;

    public required string RequestedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public string? DecidedBy { get; init; }

    public DateTimeOffset? DecidedUtc { get; init; }

    public string? DecisionNote { get; init; }

    public long Revision { get; init; } = 1;

    public bool Waives(DateTimeOffset now) => State == ExceptionState.Approved && ExpiresUtc > now;
}

public sealed record ExceptionQuery
{
    public string? BankCode { get; init; }

    public ExceptionState? State { get; init; }

    public Guid? AssetId { get; init; }

    public long AfterSeq { get; init; }

    public int PageSize { get; init; } = 100;
}

public sealed record SnapshotControl(string ControlId, int Passed, int Failed, int Waived, bool Assessed);

/// <summary>A saved compliance result for one bank (or the whole fleet when the bank is null), so trends can be shown.</summary>
public sealed record ComplianceSnapshot(Guid Id, long Seq, DateTimeOffset AtUtc, string? BankCode, int AssetsChecked, bool Truncated, double? Score, string TakenBy, IReadOnlyList<SnapshotControl> Controls);
