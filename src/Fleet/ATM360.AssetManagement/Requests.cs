namespace Atm360.AssetManagement;

public sealed record RegisterAssetRequest
{
    public required string BankCode { get; init; }

    public required string RegionCode { get; init; }

    public string? SiteCode { get; init; }

    public required string AssetTag { get; init; }

    public required FleetVendor Vendor { get; init; }

    public required string Model { get; init; }

    public required string SerialNumber { get; init; }

    public OwnershipType Ownership { get; init; } = OwnershipType.Owned;

    public string? PurchaseOrder { get; init; }

    public DateTimeOffset? ReceivedUtc { get; init; }

    public DateTimeOffset? WarrantyEndUtc { get; init; }

    public DateTimeOffset? LeaseEndUtc { get; init; }

    public string? ServiceProvider { get; init; }

    public string? Notes { get; init; }
}

/// <summary>Fields that may change after registration. A null value leaves the field as it is. Vendor, serial number and bank never change (re-register instead).</summary>
public sealed record UpdateAssetRequest
{
    public required long ExpectedVersion { get; init; }

    public string? RegionCode { get; init; }

    public string? SiteCode { get; init; }

    public string? Model { get; init; }

    public OwnershipType? Ownership { get; init; }

    public string? PurchaseOrder { get; init; }

    public DateTimeOffset? WarrantyEndUtc { get; init; }

    public DateTimeOffset? LeaseEndUtc { get; init; }

    public string? ServiceProvider { get; init; }

    public string? Notes { get; init; }
}

public sealed record AssetQuery
{
    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    public AssetState? State { get; init; }

    public string? Text { get; init; }

    /// <summary>Keyset paging: return rows with <c>Seq</c> greater than this.</summary>
    public long AfterSeq { get; init; }

    public int PageSize { get; init; } = 100;
}

public sealed record AssetPage(IReadOnlyList<Asset> Items, long? NextAfterSeq);
