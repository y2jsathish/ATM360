using Atm360.Devices;
using Atm360.Xfs.Core;

namespace Atm360.Xfs.Platform.Profiles;

/// <summary>Generic XFS: documented behaviour only, nothing vendor-specific.</summary>
public sealed class GenericXfsProfile : XfsVendorProfileBase
{
    public override string Id => "Generic";

    public override string DisplayName => "Generic XFS";

    public override VendorType Vendor => VendorType.GenericXfs;
}

/// <summary>Diebold Nixdorf (ProBase). Every value below was observed on the DN200V field test (msxfs.dll 1.12.0.2, "XFS API v2.00 to v3.50").</summary>
public sealed class DieboldNixdorfProfile : XfsVendorProfileBase
{
    public override string Id => "DN";

    public override string DisplayName => "Diebold Nixdorf (ProBase)";

    public override VendorType Vendor => VendorType.DieboldNixdorf;

    public override IReadOnlyList<string> DetectionTokens { get; } = ["diebold", "nixdorf", "probase", "dn_", "wincor"];

    public override bool FieldVerified => true;

    /// <summary>The DN manager posts service events as WM_USER+21 and system events as WM_USER+23 to a top-level window.</summary>
    public override XfsEventMessageMap EventMessages => XfsEventMessageMap.DieboldNixdorfObserved;

    /// <summary>WFSOpen answered -47 (service version too low) to the unswapped words; the swapped words opened all 11 services.</summary>
    public override IReadOnlyList<XfsVersionRange> OpenVersionAttempts { get; } =
        [Standard with { WordsSwapped = true }, Standard, Wide with { WordsSwapped = true }, Wide];

    /// <summary>WFSStartUp accepted the unswapped words.</summary>
    public override IReadOnlyList<XfsVersionRange> StartUpVersionAttempts { get; } = [Standard, Standard with { WordsSwapped = true }, Wide];

    public override IReadOnlyList<XfsVersionCompatibility> Compatibility { get; } =
    [
        new("Version 3.00: XFS API v2.00 to v3.50 (msxfs.dll 1.12.0.2)", Standard, Standard, Standard with { WordsSwapped = true },
            "DN200V field test 2026-12-11: StartUp ok unswapped; Open -47 unswapped, ok swapped; 11 of 11 services opened"),
    ];

    /// <summary>Card reader sends no idle events; SIU aux tamper index mirrors the safe door; CDM safeDoor is the authority; events reach only a top-level window.</summary>
    public override XfsCapabilityRules Capabilities { get; } = new(CardReaderPushesIdleEvents: false, SiuAuxTamperIsReliable: false, CdmIsAuthoritativeForSafeDoor: true, EventWindowTopLevel: true, CardReaderUsesVendorMediaCodes: true);
}

/// <summary>NCR APTRA. Not field-verified: documented defaults until a real NCR machine has been certified.</summary>
public sealed class NcrProfile : XfsVendorProfileBase
{
    public override string Id => "NCR";

    public override string DisplayName => "NCR (APTRA)";

    public override VendorType Vendor => VendorType.NCR;

    public override IReadOnlyList<string> DetectionTokens { get; } = ["ncr", "aptra"];
}

/// <summary>Hyosung / Nautilus Hyosung. Not field-verified.</summary>
public sealed class HyosungProfile : XfsVendorProfileBase
{
    public override string Id => "Hyosung";

    public override string DisplayName => "Hyosung";

    public override VendorType Vendor => VendorType.Hyosung;

    public override IReadOnlyList<string> DetectionTokens { get; } = ["hyosung", "nautilus"];
}

/// <summary>GRG Banking. Not field-verified.</summary>
public sealed class GrgProfile : XfsVendorProfileBase
{
    public override string Id => "GRG";

    public override string DisplayName => "GRG";

    public override VendorType Vendor => VendorType.GRG;

    public override IReadOnlyList<string> DetectionTokens { get; } = ["grg"];
}

/// <summary>OKI. Not field-verified.</summary>
public sealed class OkiProfile : XfsVendorProfileBase
{
    public override string Id => "OKI";

    public override string DisplayName => "OKI";

    public override VendorType Vendor => VendorType.OKI;

    public override IReadOnlyList<string> DetectionTokens { get; } = ["oki"];
}

/// <summary>The built-in profile set (factory). Adding a vendor means adding one class and one line in <see cref="All"/> (Rule 6).</summary>
public static class XfsVendorProfiles
{
    public static IReadOnlyList<IXfsVendorProfile> All { get; } =
    [
        new DieboldNixdorfProfile(), new NcrProfile(), new HyosungProfile(), new GrgProfile(), new OkiProfile(),
    ];

    public static IXfsVendorProfile Generic { get; } = new GenericXfsProfile();

    public static bool IsKnownId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && (id.Equals(Generic.Id, StringComparison.OrdinalIgnoreCase) || All.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));

    public static IXfsVendorProfile? ById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id.Equals(Generic.Id, StringComparison.OrdinalIgnoreCase) ? Generic : All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static IXfsVendorProfile ByDisplayName(string? name) =>
        All.FirstOrDefault(p => p.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Generic;

    public static IXfsVendorProfile ByVendor(VendorType vendor) => All.FirstOrDefault(p => p.Vendor == vendor) ?? Generic;
}
