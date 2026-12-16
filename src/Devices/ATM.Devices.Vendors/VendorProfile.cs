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

    /// <summary>The native memory reader for CIM structures. Null uses the process default (bounded by VirtualQuery on Windows; reads nothing elsewhere). Tests set a fake.</summary>
    public Atm360.Xfs.Cim.INativeMemory? NativeMemory { get; set; }

    /// <summary>Per-call XFS timeout for status reads. Null uses the XFS manager default.</summary>
    public TimeSpan? CallTimeout { get; set; }

    /// <summary>
    /// Detection tokens are the vendors' own names as they appear in provider descriptions. They are a convenience for
    /// auto-detection only; set <see cref="DeviceDescriptor.Vendor"/> explicitly where certainty matters.
    /// </summary>
    private static IEnumerable<VendorProfile> DefaultProfiles()
    {
        // detection tokens come from the shared platform profiles: one list for the Agent and the Explorer
        static VendorProfile From(VendorType vendor, string displayName) => new()
        {
            Vendor = vendor,
            DisplayName = displayName,
            DetectionTokens = [.. Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.ByVendor(vendor).DetectionTokens],
        };

        yield return From(VendorType.DieboldNixdorf, "Diebold Nixdorf");
        yield return From(VendorType.NCR, "NCR");
        yield return From(VendorType.Hyosung, "Hyosung");
        yield return From(VendorType.GRG, "GRG Banking");
        yield return From(VendorType.OKI, "OKI");
        yield return new VendorProfile { Vendor = VendorType.GenericXfs, DisplayName = "Generic CEN/XFS" };
    }
}
