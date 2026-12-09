using Atm360.Devices.Xfs;

namespace Atm360.Devices.Vendors;

/// <summary>
/// Data that distinguishes one vendor from another for monitoring purposes. It is configuration, not code, because the
/// facts in it (provider description text, extension key names) are learned from each vendor's documentation or a lab
/// capture and change with firmware and SP versions.
/// </summary>
public sealed class VendorProfile
{
    public required VendorType Vendor { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Whole-word, case-insensitive tokens searched for in the XFS service and SPI version description to recognise the vendor.</summary>
    public List<string> DetectionTokens { get; init; } = [];

    /// <summary>Rules mapping the vendor's lpszExtra keys to common signals. Empty until populated from the vendor's documentation or a lab capture.</summary>
    public List<ExtraSignalRule> ExtraSignalRules { get; init; } = [];
}

public sealed class VendorAdapterOptions
{
    public VendorAdapterOptions()
    {
        foreach (var p in DefaultProfiles())
        {
            Profiles[p.Vendor] = p;
        }
    }

    public Dictionary<VendorType, VendorProfile> Profiles { get; } = [];

    public TranslationPolicy Policy { get; } = new();

    public XfsLayoutOptions Layout { get; } = new();

    /// <summary>Per-call XFS timeout for status reads. Null uses the XFS manager default.</summary>
    public TimeSpan? CallTimeout { get; set; }

    /// <summary>
    /// Detection tokens are the vendors' own names as they appear in provider descriptions. They are a convenience for
    /// auto-detection only; set <see cref="DeviceDescriptor.Vendor"/> explicitly where certainty matters.
    /// </summary>
    private static IEnumerable<VendorProfile> DefaultProfiles()
    {
        yield return new VendorProfile { Vendor = VendorType.DieboldNixdorf, DisplayName = "Diebold Nixdorf", DetectionTokens = ["Diebold", "Nixdorf", "Wincor"] };
        yield return new VendorProfile { Vendor = VendorType.NCR, DisplayName = "NCR", DetectionTokens = ["NCR"] };
        yield return new VendorProfile { Vendor = VendorType.Hyosung, DisplayName = "Hyosung", DetectionTokens = ["Hyosung", "Nautilus"] };
        yield return new VendorProfile { Vendor = VendorType.GRG, DisplayName = "GRG Banking", DetectionTokens = ["GRG"] };
        yield return new VendorProfile { Vendor = VendorType.OKI, DisplayName = "OKI", DetectionTokens = ["OKI"] };
        yield return new VendorProfile { Vendor = VendorType.GenericXfs, DisplayName = "Generic CEN/XFS" };
    }
}
