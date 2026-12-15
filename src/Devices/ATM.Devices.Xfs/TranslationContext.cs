using Atm360.Xfs;
using Atm360.Xfs.Cim;
using Atm360.Xfs.Platform.Profiles;

namespace Atm360.Devices.Xfs;

public sealed class TranslationPolicy
{
    /// <summary>Used only when the device reports no minimum for a unit: a unit at or below this fill percentage is Low.</summary>
    public double FallbackLowCashPercent { get; set; } = 20;

    /// <summary>CIM cash-unit reading (WFS_INF_CIM_CASH_UNIT_INFO). Read only.</summary>
    public CimOptions Cim { get; } = new();
}

/// <summary>
/// An operator's confirmation that one CIM logical unit's identity matches the DN diagnostics screen. A unit is marked <see cref="CashDataQuality.Verified"/> only when
/// an entry here matches what the Agent decoded (logical number, and every other field the entry names). The Agent never confirms a unit by itself, and the
/// confirmation covers identity and decoding, not the live count.
/// </summary>
public sealed class CimConfirmedUnit
{
    public int LogicalNumber { get; set; }

    public string? PhysicalUnitId { get; set; }

    public string? Currency { get; set; }

    public long? Denomination { get; set; }

    public string? ConfirmedBy { get; set; }

    public string? Evidence { get; set; }
}

public sealed class CimOptions
{
    /// <summary>Read the CIM cash-unit list with every CIM status read. A failed read leaves the status intact and the units "not reported".</summary>
    public bool ReadCashUnits { get; set; } = true;

    /// <summary>Also read WFS_INF_CIM_BANKNOTE_TYPES, once per <see cref="CacheNoteTypes"/>, to give note ids a currency and face value.</summary>
    public bool ReadNoteTypes { get; set; } = true;

    public TimeSpan CacheNoteTypes { get; set; } = TimeSpan.FromHours(1);

    /// <summary>After the service answers InvalidCategory or UnsupportedCategory the category is not asked again for this long.</summary>
    public TimeSpan UnsupportedRetry { get; set; } = TimeSpan.FromHours(1);

    public List<CimConfirmedUnit> ConfirmedUnits { get; } = [];
}

/// <summary>
/// Where in each status structure the lpszExtra pointer sits. Null means "do not dereference it": a wrong pointer read is an
/// access violation, which .NET cannot catch, so a layout that has not been confirmed for a class is simply not followed.
/// Defaults are set only for classes whose leading fields are stable across XFS 2.x and 3.x [verify].
/// </summary>
public sealed class XfsLayoutOptions
{
    public Dictionary<XfsServiceClass, int?> ExtraPointerOffset { get; } = new()
    {
        [XfsServiceClass.Idc] = 12,
        [XfsServiceClass.Cdm] = 8 + nint.Size,
        [XfsServiceClass.Cim] = 16 + nint.Size,
        [XfsServiceClass.Ptr] = null,
        [XfsServiceClass.Pin] = null,
        [XfsServiceClass.Siu] = null,
    };

    /// <summary>Decode the CDM cash unit list. On by default: the list structure is the same in every XFS 3.x CDM.</summary>
    public bool DecodeCashUnits { get; set; } = true;

    /// <summary>Largest unit count accepted before the payload is treated as corrupt.</summary>
    public int MaxCashUnits { get; set; } = 64;
}

/// <summary>Everything a translator needs besides the bytes. Immutable once built; shared by all devices of one vendor.</summary>
public sealed record TranslationContext(
    VendorType Vendor,
    IVendorExtrasStrategy Extras,
    TranslationPolicy Policy,
    XfsLayoutOptions Layout,
    TimeProvider Time,
    XfsCapabilityRules? CapabilityOverride = null,
    INativeMemory? NativeMemory = null)
{
    private INativeMemory? _memory = NativeMemory;

    /// <summary>The bounded native memory reader used for CIM structures. On non-Windows it reads nothing (CIM units are then "not reported").</summary>
    public INativeMemory Memory => _memory ??= NativeMemories.CreateDefault();

    /// <summary>
    /// The vendor's capability rules. Translators read these and never test the vendor name (Rule 5). Unless a test or a site sets
    /// <see cref="CapabilityOverride"/>, they come from the vendor profile in the shared platform.
    /// </summary>
    public XfsCapabilityRules Capabilities => CapabilityOverride ?? XfsVendorProfiles.ByVendor(Vendor).Capabilities;

    public static TranslationContext Generic { get; } = new(
        VendorType.GenericXfs, NullVendorExtrasStrategy.Instance, new TranslationPolicy(), new XfsLayoutOptions(), TimeProvider.System);
}
