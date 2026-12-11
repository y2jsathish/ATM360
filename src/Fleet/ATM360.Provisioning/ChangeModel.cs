using Atm360.AssetManagement;

namespace Atm360.Provisioning;

/// <summary>Same values as the <c>Type</c> column of <c>fleet.ChangeRequest</c>.</summary>
public enum ChangeType : byte
{
    Standard = 1,
    Normal = 2,
    Emergency = 3,
}

public enum ChangeRisk : byte
{
    Low = 1,
    Medium = 2,
    High = 3,
}

/// <summary>Same values as the <c>State</c> column.</summary>
public enum ChangeState : byte
{
    Draft = 1,
    Submitted = 2,
    Approved = 3,
    Rejected = 4,
    Implemented = 5,
    Failed = 6,
    Cancelled = 7,
}

/// <summary>
/// A request to change something in the fleet, with a planned window. The platform keeps the record and the approval. It does not carry the change out.
/// Bank is required. A change with no region covers the whole bank, and one with no vendor covers every vendor.
/// </summary>
public sealed record ChangeRequest
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public required ChangeType Type { get; init; }

    public required ChangeRisk Risk { get; init; }

    public required string BankCode { get; init; }

    public string? RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    public required DateTimeOffset PlannedStartUtc { get; init; }

    public required DateTimeOffset PlannedEndUtc { get; init; }

    public ChangeState State { get; init; } = ChangeState.Draft;

    public required string RequestedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? SubmittedUtc { get; init; }

    public string? DecidedBy { get; init; }

    public DateTimeOffset? DecidedUtc { get; init; }

    public string? DecisionNote { get; init; }

    /// <summary>An emergency change was approved inside a freeze window. Kept so reports can show it.</summary>
    public bool OverridesFreeze { get; init; }

    public string? ClosedBy { get; init; }

    public DateTimeOffset? ClosedUtc { get; init; }

    public string? CloseNote { get; init; }

    public long Revision { get; init; } = 1;

    public string Reference => $"CHG-{Seq:D6}";
}

public sealed record NewChange(string Title, string? Description, ChangeType Type, ChangeRisk Risk, string BankCode, string? RegionCode, FleetVendor? Vendor, DateTimeOffset PlannedStartUtc, DateTimeOffset PlannedEndUtc);

/// <summary>A period in which changes and release rings are not approved or started (emergency changes excepted, and flagged). Null bank means every bank, null region every region of the bank.</summary>
public sealed record FreezeWindow
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string Name { get; init; }

    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public required DateTimeOffset StartUtc { get; init; }

    public required DateTimeOffset EndUtc { get; init; }

    public required string Reason { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public string? CancelledBy { get; init; }

    public DateTimeOffset? CancelledUtc { get; init; }

    public long Revision { get; init; } = 1;

    public bool IsCancelled => CancelledBy is not null;

    /// <summary>Does this window apply to a thing in the given bank and region (null region means the whole bank)?</summary>
    public bool Covers(string bank, string? region) =>
        (BankCode is null || string.Equals(BankCode, bank, StringComparison.OrdinalIgnoreCase))
        && (RegionCode is null || region is null || string.Equals(RegionCode, region, StringComparison.OrdinalIgnoreCase));

    public bool Overlaps(DateTimeOffset start, DateTimeOffset end) => start < EndUtc && end > StartUtc;
}

/// <summary>One row of an append-only history, for a change, a freeze window or a release.</summary>
public sealed record RecordEvent(Guid RecordId, DateTimeOffset AtUtc, string Actor, string Action, string? Detail);

public sealed record ChangeQuery
{
    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public ChangeState? State { get; init; }

    public ChangeType? Type { get; init; }

    public long AfterSeq { get; init; }

    public int PageSize { get; init; } = 100;
}

/// <summary>What a caller may see of a record that has a bank, an optional region and an optional vendor. A missing region or vendor needs an unrestricted scope for that dimension.</summary>
public static class ScopeRules
{
    public static bool Allows(FleetScope scope, string bank, string? region, FleetVendor? vendor) =>
        (scope.Banks is null || scope.Banks.Contains(bank, StringComparer.OrdinalIgnoreCase))
        && (scope.Regions is null || (region is not null && scope.Regions.Contains(region, StringComparer.OrdinalIgnoreCase)))
        && (scope.Vendors is null || (vendor is not null && scope.Vendors.Contains(vendor.Value)));
}
