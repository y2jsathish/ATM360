namespace Atm360.AssetManagement;

/// <summary>
/// What a caller may see: banks, regions and vendors. A null set means "any" for that dimension. A row outside the scope is reported as not found,
/// so a caller cannot tell it exists.
/// </summary>
public sealed record FleetScope(IReadOnlySet<string>? Banks = null, IReadOnlySet<string>? Regions = null, IReadOnlySet<FleetVendor>? Vendors = null)
{
    public static FleetScope All { get; } = new();

    public bool Allows(string bankCode, string regionCode, FleetVendor vendor) =>
        (Banks is null || Banks.Contains(bankCode, StringComparer.OrdinalIgnoreCase))
        && (Regions is null || Regions.Contains(regionCode, StringComparer.OrdinalIgnoreCase))
        && (Vendors is null || Vendors.Contains(vendor));

    public bool Allows(Asset a) => Allows(a.BankCode, a.RegionCode, a.Vendor);
}
