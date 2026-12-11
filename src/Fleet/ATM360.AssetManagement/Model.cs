namespace Atm360.AssetManagement;

/// <summary>Same values as <c>ref.VendorType</c>. Vendor specifics are data (Phase 18M), not code.</summary>
public enum FleetVendor : byte
{
    Unknown = 0,
    DieboldNixdorf = 1,
    Ncr = 2,
    Hyosung = 3,
    Grg = 4,
    Oki = 5,
    GenericXfs = 6,
}

/// <summary>Same values as <c>fleet.AssetState</c>.</summary>
public enum AssetState : byte
{
    Ordered = 1,
    Received = 2,
    InStock = 3,
    Provisioning = 4,
    Active = 5,
    Maintenance = 6,
    Decommissioning = 7,
    Decommissioned = 8,
    Disposed = 9,
    Lost = 10,
    Cancelled = 11,
}

/// <summary>Same values as <c>fleet.OwnershipType</c>.</summary>
public enum OwnershipType : byte
{
    Owned = 1,
    Leased = 2,
    ManagedService = 3,
    ThirdParty = 4,
}

/// <summary>
/// One registered machine. This is a record about the physical terminal, never about money or customers: there is deliberately no field for cash,
/// cards, PINs, keys, accounts or transactions. <see cref="Version"/> changes on every write and is how two editors are kept from overwriting each other.
/// </summary>
public sealed record Asset
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string BankCode { get; init; }

    public required string RegionCode { get; init; }

    public string? SiteCode { get; init; }

    public required string AssetTag { get; init; }

    public required FleetVendor Vendor { get; init; }

    public required string Model { get; init; }

    public required string SerialNumber { get; init; }

    public string? TerminalId { get; init; }

    public int? AtmId { get; init; }

    public AssetState State { get; init; } = AssetState.Ordered;

    public OwnershipType Ownership { get; init; } = OwnershipType.Owned;

    public string? PurchaseOrder { get; init; }

    public DateTimeOffset? ReceivedUtc { get; init; }

    public DateTimeOffset? CommissionedUtc { get; init; }

    public DateTimeOffset? WarrantyEndUtc { get; init; }

    public DateTimeOffset? LeaseEndUtc { get; init; }

    public string? ServiceProvider { get; init; }

    public string? Notes { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset ModifiedUtc { get; init; }

    public long Version { get; init; } = 1;
}

public sealed record Bank(string Code, string Name, bool IsActive = true);

public sealed record Region(string BankCode, string Code, string Name, bool IsActive = true);

public sealed record Site(string BankCode, string RegionCode, string Code, string Name, string? City = null, string? Country = null, double? Latitude = null, double? Longitude = null, bool IsActive = true);

/// <summary>One row of the append-only lifecycle trail.</summary>
public sealed record AssetStateChange(Guid AssetId, AssetState? From, AssetState To, DateTimeOffset AtUtc, string RequestedBy, string? ApprovedBy, string? Reason, string? ChangeRef);

/// <summary>One row of the append-only field audit.</summary>
public sealed record AssetFieldChange(Guid AssetId, DateTimeOffset AtUtc, string ChangedBy, string Field, string? OldValue, string? NewValue);
