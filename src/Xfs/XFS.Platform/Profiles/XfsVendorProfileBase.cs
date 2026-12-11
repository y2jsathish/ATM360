using Atm360.Devices;
using Atm360.Xfs.Core;

namespace Atm360.Xfs.Platform.Profiles;

/// <summary>Common ranges and defaults. A vendor profile overrides only what the vendor does differently (inheritance model).</summary>
public abstract class XfsVendorProfileBase : IXfsVendorProfile
{
    protected static readonly XfsVersionRange Standard = new(new XfsVersion(2, 0), new XfsVersion(3, 50));
    protected static readonly XfsVersionRange Wide = new(new XfsVersion(1, 0), new XfsVersion(3, 50));

    public abstract string Id { get; }

    public abstract string DisplayName { get; }

    public abstract VendorType Vendor { get; }

    public virtual IReadOnlyList<string> DetectionTokens => [];

    public virtual bool FieldVerified => false;

    public virtual XfsEventMessageMap EventMessages => XfsEventMessageMap.Documented;

    /// <summary>Documented encoding first, then the swapped words, then the wide range both ways.</summary>
    public virtual IReadOnlyList<XfsVersionRange> OpenVersionAttempts { get; } =
        [Standard, Standard with { WordsSwapped = true }, Wide, Wide with { WordsSwapped = true }];

    public virtual IReadOnlyList<XfsVersionRange> StartUpVersionAttempts { get; } =
        [Standard, Standard with { WordsSwapped = true }, Wide];

    public virtual IReadOnlyList<XfsVersionCompatibility> Compatibility => [];

    public virtual XfsCapabilityRules Capabilities => XfsCapabilityRules.Default;
}
