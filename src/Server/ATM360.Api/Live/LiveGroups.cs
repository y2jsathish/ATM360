using Atm360.Api.Contracts;
using Atm360.Api.Security;

namespace Atm360.Api.Live;

/// <summary>
/// Group names and the rules for who may join which group, in one pure place so the hub and the notifier cannot disagree.
/// A group never carries a filter the sender cannot apply: a region group has no vendor filter, so a vendor-restricted caller may not join it;
/// a vendor group has no region filter, so a region-restricted caller may not join it; the region and vendor group carries both.
/// </summary>
public static class LiveGroups
{
    public const string Fleet = "fleet";

    public static string Atm(string terminalId) => "atm:" + terminalId.ToUpperInvariant();

    public static string Region(string region) => "region:" + region.ToUpperInvariant();

    public static string Vendor(byte vendorType) => "vendor:" + RefNames.VendorType.Name(vendorType).ToUpperInvariant();

    public static string RegionVendor(string region, byte vendorType) => "rv:" + region.ToUpperInvariant() + "|" + RefNames.VendorType.Name(vendorType).ToUpperInvariant();

    /// <summary>Alert-only channels. A client that only wants alerts joins these and never receives the event firehose.</summary>
    public static string AlertChannelFleet => "alerts:fleet";

    public static string AlertChannelCritical => "alerts:critical";

    public static string AlertChannelRegion(string region) => "alerts:region:" + region.ToUpperInvariant();

    public static string AlertChannelVendor(byte vendorType) => "alerts:vendor:" + RefNames.VendorType.Name(vendorType).ToUpperInvariant();

    public static string AlertChannelRegionVendor(string region, byte vendorType) => "alerts:rv:" + region.ToUpperInvariant() + "|" + RefNames.VendorType.Name(vendorType).ToUpperInvariant();

    /// <summary>Everything a pushed event or status change for this ATM is sent to.</summary>
    public static IReadOnlyList<string> ForEvent(string terminalId, string region, byte vendorType) =>
        [Atm(terminalId), Region(region), Vendor(vendorType), RegionVendor(region, vendorType), Fleet];

    /// <summary>Everything a changed alert is sent to: the event groups plus the alert-only channels.</summary>
    public static IReadOnlyList<string> ForAlert(string terminalId, string region, byte vendorType, bool critical)
    {
        var groups = new List<string>(ForEvent(terminalId, region, vendorType))
        {
            AlertChannelFleet, AlertChannelRegion(region), AlertChannelVendor(vendorType), AlertChannelRegionVendor(region, vendorType),
        };
        if (critical)
        {
            groups.Add(AlertChannelCritical);
        }

        return groups;
    }

    public static bool CanJoinFleet(ScopeContext s) => s.All;

    public static bool CanJoinRegion(ScopeContext s, string region) => s.HasAnyAccess && !s.IsVendorRestricted && (s.All || s.Regions.Contains(region));

    public static bool CanJoinVendor(ScopeContext s, byte vendorType) => s.HasAnyAccess && !s.IsRegionRestricted && (s.All || s.Vendors.Contains(vendorType));

    public static bool CanJoinRegionVendor(ScopeContext s, string region, byte vendorType) => s.Allows(region, vendorType);

    /// <summary>Parses "fleet", "critical", "region:R", "vendor:V" or "region:R:vendor:V" and returns the group name when the scope allows it.</summary>
    public static bool TryAlertChannel(ScopeContext s, string channel, out string group)
    {
        group = string.Empty;
        var parts = (channel ?? string.Empty).Split(':', StringSplitOptions.TrimEntries);
        switch (parts)
        {
            case ["fleet"] when CanJoinFleet(s):
                group = AlertChannelFleet;
                return true;
            case ["critical"] when CanJoinFleet(s):
                group = AlertChannelCritical;
                return true;
            case ["region", var r] when r.Length > 0 && CanJoinRegion(s, r):
                group = AlertChannelRegion(r);
                return true;
            case ["vendor", var v] when ScopeContext.VendorNames.TryGetValue(v, out var vt) && CanJoinVendor(s, vt):
                group = AlertChannelVendor(vt);
                return true;
            case ["region", var r2, "vendor", var v2] when r2.Length > 0 && ScopeContext.VendorNames.TryGetValue(v2, out var vt2) && CanJoinRegionVendor(s, r2, vt2):
                group = AlertChannelRegionVendor(r2, vt2);
                return true;
            default:
                return false;
        }
    }
}
