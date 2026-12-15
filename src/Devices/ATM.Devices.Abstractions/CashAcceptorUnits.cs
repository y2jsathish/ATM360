namespace Atm360.Devices;

/// <summary>One physical cash unit behind a CIM logical unit (WFSCIMPHCU). Everything optional is null when it was not reported.</summary>
public sealed record CashAcceptorPhysicalUnit
{
    public string? PhysicalUnitId { get; init; }

    public string? PositionName { get; init; }

    /// <summary>The physical unit's own count (ulCount). Null when the status says the values are not available.</summary>
    public int? NoteCount { get; init; }

    public int RawStatus { get; init; }

    public string? StatusLabel { get; init; }

    public CashState Status { get; init; }
}

/// <summary>
/// One CIM logical cash unit (WFSCIMCASHIN), vendor-neutral and null-preserving. <see cref="LogicalNumber"/> is usNumber as received: not assumed unique or
/// sequential. <see cref="PhysicalUnitId"/> is cUnitID, which is a physical id and repeats across logical units. Fields the specification says are not
/// meaningful for the unit (no denomination for a mixed unit, no item count for a retract unit or when values are not available) are null, never zero.
/// A unit is <see cref="CashDataQuality.Verified"/> only through an operator-supplied confirmation; the reader itself reports Reported at most.
/// </summary>
public sealed record CashAcceptorUnit
{
    public required int LogicalNumber { get; init; }

    public string? PhysicalUnitId { get; init; }

    public int RawType { get; init; }

    public string? TypeLabel { get; init; }

    public CassetteType UnitType { get; init; }

    public int? RawCdmType { get; init; }

    public string? CdmTypeLabel { get; init; }

    public int RawStatus { get; init; }

    public string? StatusLabel { get; init; }

    public CashState Status { get; init; }

    public string? Currency { get; init; }

    /// <summary>Face value as reported in minimum dispense units (the currency exponent is not applied); null for mixed or not-applicable units.</summary>
    public long? Denomination { get; init; }

    public int? NoteCount { get; init; }

    public int? Minimum { get; init; }

    public string? Name { get; init; }

    public bool? AppLock { get; init; }

    public IReadOnlyList<DenominationCounter> Counters { get; init; } = [];

    public IReadOnlyList<CashAcceptorPhysicalUnit> PhysicalUnits { get; init; } = [];

    /// <summary>False when the structure failed a range check: the raw fields are kept, no value above is populated.</summary>
    public bool Decoded { get; init; } = true;

    public CashDataQuality DataQuality { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>Every numeric field by its specification name, as received.</summary>
    public IReadOnlyDictionary<string, long> RawFields { get; init; } = new Dictionary<string, long>();
}
