namespace Atm360.Xfs.Cim;

/// <summary>
/// CEN/XFS 3.50 CIM constants. Every number here was read from CWA 16926-15:2022 (the header listing at the end of the specification and sections 5.3, 5.6 and 7)
/// and, for the cash-unit structures, matched byte for byte against a real DN200V capture (Explorer 1.2.1 Stage A, PR 88). Nothing here is recalled from memory.
/// </summary>
public static class CimIds
{
    public const uint ServiceOffset = 1300;

    /// <summary>WFS_INF_CIM_CASH_UNIT_INFO = CIM_SERVICE_OFFSET + 3.</summary>
    public const uint InfCashUnitInfo = 1303;

    /// <summary>WFS_INF_CIM_BANKNOTE_TYPES = CIM_SERVICE_OFFSET + 6.</summary>
    public const uint InfBanknoteTypes = 1306;

    public const uint SrveSafeDoorOpen = 1301;
    public const uint SrveSafeDoorClosed = 1302;
    public const uint UsreCashUnitThreshold = 1303;
    public const uint SrveCashUnitInfoChanged = 1304;
    public const uint SrveCountsChanged = 1308;
    public const uint SrveDevicePosition = 1318;
}

public static class CimLabels
{
    /// <summary>usStatus (WFS_CIM_STATCU*), CWA 16926-15:2022 5.3.</summary>
    public static string? Status(int raw) => raw switch
    {
        0 => "STATCUOK", 1 => "STATCUFULL", 2 => "STATCUHIGH", 3 => "STATCULOW", 4 => "STATCUEMPTY",
        5 => "STATCUINOP", 6 => "STATCUMISSING", 7 => "STATCUNOVAL", 8 => "STATCUNOREF", 9 => "STATCUMANIP",
        _ => null,
    };

    /// <summary>fwType (WFS_CIM_TYPE*), CWA 16926-15:2022 5.3.</summary>
    public static string? Type(long raw) => raw switch
    {
        1 => "TYPERECYCLING", 2 => "TYPECASHIN", 3 => "TYPEREPCONTAINER", 4 => "TYPERETRACTCASSETTE", 5 => "TYPEREJECT", 6 => "TYPECDMSPECIFIC",
        _ => null,
    };

    /// <summary>usCDMType (WFS_CDM_TYPE*), CWA 16926-5:2022. Only meaningful for CDM-specific units.</summary>
    public static string? CdmType(int raw) => raw switch
    {
        1 => "CDM_TYPENA", 2 => "CDM_TYPEREJECTCASSETTE", 3 => "CDM_TYPEBILLCASSETTE", 4 => "CDM_TYPECOINCYLINDER", 5 => "CDM_TYPECOINDISPENSER",
        6 => "CDM_TYPERETRACTCASSETTE", 7 => "CDM_TYPECOUPON", 8 => "CDM_TYPEDOCUMENT", 11 => "CDM_TYPEREPCONTAINER", 12 => "CDM_TYPERECYCLING",
        _ => null,
    };
}

public sealed record CimPhysicalUnitRaw
{
    public string? PositionName { get; init; }

    public required string UnitId { get; init; }

    public uint CashInCount { get; init; }

    public uint Count { get; init; }

    public uint Maximum { get; init; }

    public ushort Status { get; init; }

    public bool HardwareSensors { get; init; }

    public uint InitialCount { get; init; }

    public uint DispensedCount { get; init; }

    public uint PresentedCount { get; init; }

    public uint RetractedCount { get; init; }

    public uint RejectCount { get; init; }

    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();
}

public sealed record CimNoteNumber(ushort NoteId, uint Count);

/// <summary>
/// One WFSCIMCASHIN exactly as the service provider reported it. Nothing is interpreted: <see cref="Number"/> is usNumber as received (not assumed unique or
/// sequential), <see cref="UnitId"/> is cUnitID (a PHYSICAL id that repeats across logical units on the DN200V), and the counts are the raw unsigned values.
/// A unit that fails the plausibility checks keeps its raw values but is flagged <see cref="Plausible"/> = false and must not be used for counting.
/// </summary>
public sealed record CimLogicalUnitRaw
{
    public ushort Number { get; init; }

    public uint FwType { get; init; }

    public uint FwItemType { get; init; }

    public string UnitId { get; init; } = string.Empty;

    public string CurrencyId { get; init; } = string.Empty;

    public uint Values { get; init; }

    public uint CashInCount { get; init; }

    public uint Count { get; init; }

    public uint Maximum { get; init; }

    public ushort Status { get; init; }

    public bool AppLock { get; init; }

    public bool NoteListPresent { get; init; }

    public IReadOnlyList<CimNoteNumber> Notes { get; init; } = [];

    public IReadOnlyList<ushort> NoteIds { get; init; } = [];

    public ushort DeclaredPhysicalCount { get; init; }

    public IReadOnlyList<CimPhysicalUnitRaw> Physical { get; init; } = [];

    public ushort CdmType { get; init; }

    public string? Name { get; init; }

    public uint InitialCount { get; init; }

    public uint DispensedCount { get; init; }

    public uint PresentedCount { get; init; }

    public uint RetractedCount { get; init; }

    public uint RejectCount { get; init; }

    public uint Minimum { get; init; }

    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();

    /// <summary>False when a field failed a specification range check. Values are then preserved but not published.</summary>
    public bool Plausible { get; init; } = true;

    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>Every numeric field by its specification name, for export and audit.</summary>
    public IReadOnlyDictionary<string, long> RawFields { get; init; } = new Dictionary<string, long>();
}

public sealed record CimCashUnitList(ushort DeclaredCount, IReadOnlyList<CimLogicalUnitRaw> Units, IReadOnlyList<string> Diagnostics, bool RootReadable);

/// <summary>An entry of WFS_INF_CIM_BANKNOTE_TYPES (WFSCIMNOTETYPE).</summary>
public sealed record CimNoteType(ushort NoteId, string CurrencyId, uint Values, ushort Release, bool Configured);

public sealed record CimNoteTypeList(IReadOnlyList<CimNoteType> Types, IReadOnlyList<string> Diagnostics);

public sealed class CimDecodeLimits
{
    public int MaxUnits { get; init; } = 64;

    public int MaxPhysicalPerUnit { get; init; } = 64;

    public int MaxNoteEntries { get; init; } = 256;

    public int MaxStringChars { get; init; } = 64;

    public int MaxExtraBytes { get; init; } = 1024;

    public static CimDecodeLimits Default { get; } = new();
}
