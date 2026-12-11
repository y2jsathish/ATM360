using Atm360.AssetManagement;

namespace Atm360.Provisioning;

/// <summary>Same values as the <c>State</c> column of <c>fleet.Release</c>.</summary>
public enum ReleaseState : byte
{
    Draft = 1,
    Approved = 2,
    InProgress = 3,
    Completed = 4,
    Halted = 5,
    Cancelled = 6,
}

/// <summary>Same values as the <c>State</c> column of <c>fleet.ReleaseRing</c>.</summary>
public enum RingState : byte
{
    Pending = 1,
    Active = 2,
    Done = 3,
    Failed = 4,
}

/// <summary>Same values as the <c>Kind</c> column of <c>fleet.ReleaseItem</c>.</summary>
public enum ReleaseItemKind : byte
{
    Firmware = 1,
    Baseline = 2,
    Other = 3,
}

/// <summary>One thing a release contains. Firmware and Baseline items point at an approved catalogue entry (checked when the release is approved). Other is free text.</summary>
public sealed record ReleaseItem(ReleaseItemKind Kind, string Reference, string Description);

/// <summary>
/// One wave of a release (for example pilot, then a region, then everyone). People move a ring through its states as the work happens elsewhere.
/// The next ring can start only after this one is done and its soak time has passed.
/// </summary>
public sealed record ReleaseRing(int No, string Name, int SoakHours, RingState State = RingState.Pending, string? StartedBy = null, DateTimeOffset? StartedUtc = null, DateTimeOffset? DoneUtc = null, string? Note = null);

public sealed record Release
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string Name { get; init; }

    public required string Version { get; init; }

    public string? Description { get; init; }

    public required string BankCode { get; init; }

    public string? RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    /// <summary>The approved change that authorises this release.</summary>
    public required Guid ChangeId { get; init; }

    public ReleaseState State { get; init; } = ReleaseState.Draft;

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public string? ApprovedBy { get; init; }

    public DateTimeOffset? ApprovedUtc { get; init; }

    public string? CloseNote { get; init; }

    public required IReadOnlyList<ReleaseItem> Items { get; init; }

    public required IReadOnlyList<ReleaseRing> Rings { get; init; }

    public long Revision { get; init; } = 1;
}

public sealed record NewRelease(string Name, string Version, string? Description, string BankCode, string? RegionCode, FleetVendor? Vendor, Guid ChangeId, IReadOnlyList<ReleaseItem> Items, IReadOnlyList<ReleaseRing> Rings);

public sealed record ReleaseQuery
{
    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public ReleaseState? State { get; init; }

    public long AfterSeq { get; init; }

    public int PageSize { get; init; } = 100;
}

/// <summary>Checks that something a release points at is real and approved. The default accepts only free-text items; the SQL registration adds the firmware and baseline catalogues.</summary>
public interface IReleaseItemVerifier
{
    /// <summary>Null when the item is acceptable, otherwise what is wrong.</summary>
    Task<string?> VerifyAsync(ReleaseItem item, CancellationToken ct);
}

public sealed class FreeTextOnlyVerifier : IReleaseItemVerifier
{
    public Task<string?> VerifyAsync(ReleaseItem item, CancellationToken ct) =>
        Task.FromResult<string?>(item.Kind == ReleaseItemKind.Other ? null : $"{item.Kind} items cannot be verified here. Register a verifier or use an Other item.");
}
