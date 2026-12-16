namespace Atm360.Devices;

/// <summary>How far a cash-unit value can be trusted. Never inferred upward: a value that was not reported is Unknown, not zero.</summary>
public enum CashDataQuality
{
    /// <summary>Not known (no read, or the field was not in the response).</summary>
    Unknown = 0,

    /// <summary>The service provider reported the unit but the data is not usable for counts (for example no note count).</summary>
    Unsupported,

    /// <summary>Some fields are reported, others are not.</summary>
    Partial,

    /// <summary>Every field used for counting was reported by the service provider.</summary>
    Reported,

    /// <summary>Reported and confirmed against an independent source (for example the DN native tool). Set only by an operator-supplied confirmation, never by the Agent.</summary>
    Verified,
}

/// <summary>
/// Vendor-neutral, nullable view of one cash unit at one moment. Every optional field is null when the service provider did not report it:
/// null means "not reported", never zero. Built from what the XFS response contained; nothing here is estimated.
/// </summary>
public sealed record CashUnitObservation
{
    public required string AtmId { get; init; }

    public required string DeviceId { get; init; }

    public VendorType Vendor { get; init; }

    /// <summary>XFS service class text, for example "CDM" or "CIM".</summary>
    public required string ServiceClass { get; init; }

    public required string LogicalServiceName { get; init; }

    /// <summary>Stable identity of the unit: the physical id when the service provider reports one, otherwise the logical number. Not an array position.</summary>
    public required string CashUnitId { get; init; }

    public int? LogicalNumber { get; init; }

    public string? PhysicalUnitId { get; init; }

    public CassetteType UnitType { get; init; }

    public string? Currency { get; init; }

    /// <summary>Face value of one note; null when mixed, not reported or not applicable.</summary>
    public long? Denomination { get; init; }

    public int? NoteCount { get; init; }

    public int? Capacity { get; init; }

    public int? Threshold { get; init; }

    public int? RejectCount { get; init; }

    public int? RetractCount { get; init; }

    public CashState Status { get; init; }

    public required DateTimeOffset CapturedUtc { get; init; }

    public CashDataQuality DataQuality { get; init; }

    /// <summary>Where the data came from, for example "XFS WFSGetInfo CDM cash unit info".</summary>
    public required string Source { get; init; }

    /// <summary>Counts by note type or by face value, where the service provider reports them. Empty when it does not: nothing is derived.</summary>
    public IReadOnlyList<DenominationCounter> Counters { get; init; } = [];

    /// <summary>The status code exactly as the service provider reported it (CIM usStatus), null when the source has none. Kept for audit.</summary>
    public int? RawStatusCode { get; init; }

    /// <summary>The unit type code exactly as reported (CIM fwType), null when the source has none.</summary>
    public int? RawTypeCode { get; init; }

    public string? UnitName { get; init; }

    /// <summary>The physical units behind a logical unit, where the service provider reports them. Their ids repeat across logical units on the DN200V: never a key.</summary>
    public IReadOnlyList<PhysicalUnitObservation> PhysicalUnits { get; init; } = [];

    /// <summary>Decoding notes for this unit (a range check that failed, a pointer that was not readable). Empty when there is nothing to say.</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>The key two observations of the same unit share. Includes the device so two devices can both have a "unit 1".</summary>
    public string Key => $"{DeviceId}/{CashUnitId}";

    /// <summary>The identity fields whose change means the physical unit is a different one or was reconfigured.</summary>
    internal string Configuration => $"{PhysicalUnitId}|{UnitType}|{Currency}|{Denomination}";
}

public static class CashUnitObservations
{
    /// <summary>
    /// Builds observations from the existing CDM cash-unit snapshots. Note counts and capacity are taken as reported (the CDM reader has no "not reported" for them,
    /// so a unit with no capacity is marked Partial and its capacity left null rather than zero).
    /// </summary>
    public static IReadOnlyList<CashUnitObservation> FromCdm(DeviceDescriptor descriptor, VendorType vendor, IReadOnlyList<CashUnitSnapshot> units, DateTimeOffset capturedUtc, string serviceClass = "CDM")
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(units);
        var list = new List<CashUnitObservation>(units.Count);
        foreach (var u in units)
        {
            var hasCapacity = u.Maximum > 0;
            list.Add(new CashUnitObservation
            {
                AtmId = descriptor.AtmId ?? descriptor.DeviceId,
                DeviceId = descriptor.DeviceId,
                Vendor = vendor,
                ServiceClass = serviceClass,
                LogicalServiceName = descriptor.LogicalName,
                CashUnitId = !string.IsNullOrWhiteSpace(u.UnitId) ? u.UnitId! : $"#{u.Number}",
                LogicalNumber = u.Number,
                PhysicalUnitId = string.IsNullOrWhiteSpace(u.UnitId) ? null : u.UnitId,
                UnitType = u.Type,
                Currency = u.Currency is { Length: 3 } c ? c.ToUpperInvariant() : null,
                Denomination = u.Denomination > 0 ? u.Denomination : null,
                NoteCount = u.Count >= 0 ? u.Count : null,
                Capacity = hasCapacity ? u.Maximum : null,
                Threshold = u.Minimum > 0 ? u.Minimum : null,
                RejectCount = u.Type == CassetteType.Reject ? null : (u.RejectCount > 0 ? u.RejectCount : null),
                RetractCount = null,
                Status = u.State,
                CapturedUtc = capturedUtc,
                DataQuality = u.Count < 0 ? CashDataQuality.Unknown : hasCapacity ? CashDataQuality.Reported : CashDataQuality.Partial,
                Source = "XFS WFSGetInfo CDM cash unit info",
            });
        }

        return list;
    }

    /// <summary>
    /// Builds observations from the CIM cash-unit read. The unit is identified by its LOGICAL number ("L" + usNumber): the physical id repeats across logical
    /// units on the DN200V and is carried separately. Duplicate logical numbers are kept apart by position and flagged, never merged or dropped. A unit that
    /// failed decoding is Unsupported and carries no counts.
    /// </summary>
    public static IReadOnlyList<CashUnitObservation> FromCim(DeviceDescriptor descriptor, VendorType vendor, IReadOnlyList<CashAcceptorUnit> units, DateTimeOffset capturedUtc)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(units);
        var list = new List<CashUnitObservation>(units.Count);
        var seen = new Dictionary<int, int>();
        foreach (var u in units)
        {
            seen[u.LogicalNumber] = seen.GetValueOrDefault(u.LogicalNumber) + 1;
            var ordinal = seen[u.LogicalNumber];
            var id = ordinal == 1 ? $"L{u.LogicalNumber}" : $"L{u.LogicalNumber}#{ordinal}";
            list.Add(new CashUnitObservation
            {
                AtmId = descriptor.AtmId ?? descriptor.DeviceId,
                DeviceId = descriptor.DeviceId,
                Vendor = vendor,
                ServiceClass = "CIM",
                LogicalServiceName = descriptor.LogicalName,
                CashUnitId = id,
                LogicalNumber = u.LogicalNumber,
                PhysicalUnitId = u.PhysicalUnitId,
                UnitType = u.UnitType,
                Currency = u.Currency,
                Denomination = u.Denomination,
                NoteCount = u.NoteCount,
                Capacity = null,
                Threshold = u.Minimum,
                RejectCount = null,
                RetractCount = null,
                Status = u.Status,
                CapturedUtc = capturedUtc,
                DataQuality = u.DataQuality,
                Source = "XFS WFSGetInfo CIM cash unit info (1303)",
                Counters = u.Counters,
                RawStatusCode = u.RawStatus,
                RawTypeCode = u.RawType,
                UnitName = u.Name,
                PhysicalUnits = [.. u.PhysicalUnits.Select(p => new PhysicalUnitObservation(p.PhysicalUnitId, p.PositionName, p.RawStatus, p.NoteCount))],
                Diagnostics = u.Diagnostics,
            });
        }

        return list;
    }
}

public sealed record PhysicalUnitObservation(string? PhysicalUnitId, string? PositionName, int RawStatus, int? NoteCount);

/// <summary>
/// A count at note-type or face-value level. <see cref="NoteId"/> is the service provider's note identifier (CIM usNoteID); <see cref="Denomination"/> and
/// <see cref="Currency"/> are null until something authoritative supplies them (the unit's own ulValues, or WFS_INF_CIM_BANKNOTE_TYPES): a note id is never
/// turned into a face value by guesswork. <see cref="Basis"/> says where the count came from.
/// </summary>
public sealed record DenominationCounter(int? NoteId, string? Currency, long? Denomination, long Count, string Basis)
{
    public const string UnitValue = "UnitValue";
    public const string NoteNumberList = "NoteNumberList";
    public const string NoteNumberListWithBanknoteTypes = "NoteNumberList+BanknoteTypes";
}

public enum CashUnitChangeKind
{
    Inserted = 1,
    Removed,
    CountIncreased,
    CountDecreased,
    /// <summary>Same logical slot, different physical unit or identity fields: a replacement, not a count change.</summary>
    Replaced,
    /// <summary>Currency, denomination or type changed on the same physical unit.</summary>
    Reconfigured,
    StatusChanged,
    Low,
    Empty,
    Full,
    Unavailable,
    /// <summary>The count of one note type changed inside a unit (CIM note number list).</summary>
    NoteTypeCountChanged,
    /// <summary>The set of physical units behind one logical unit changed (inserted, removed, replaced or a physical status changed).</summary>
    PhysicalUnitsChanged,
}

/// <summary>
/// One observed change. <see cref="ObservedDelta"/> is arithmetic on two reported counts. It says nothing about why the count moved:
/// <see cref="InferredCause"/> stays Undetermined, because the Agent never sees whether a deposit, a replenishment, a reject or a counter reset caused it.
/// </summary>
public sealed record CashUnitChange(
    CashUnitChangeKind Kind,
    string DeviceId,
    string CashUnitId,
    CashUnitObservation? Previous,
    CashUnitObservation? Current,
    int? ObservedDelta,
    string InferredCause,
    DenominationCounter? Counter = null);

public static class CashUnitComparer
{
    public const string Undetermined = "Undetermined";

    public static IReadOnlyList<CashUnitChange> Compare(IReadOnlyList<CashUnitObservation> previous, IReadOnlyList<CashUnitObservation> current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        var changes = new List<CashUnitChange>();
        var before = previous.GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.First());
        var after = current.GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.First());

        // A slot whose physical id changed shows up as one Removed and one Inserted key; pair them by (device, logical number) and report a replacement.
        var removed = before.Keys.Except(after.Keys).ToList();
        var inserted = after.Keys.Except(before.Keys).ToList();
        foreach (var rk in removed.ToList())
        {
            var old = before[rk];
            var match = inserted.FirstOrDefault(ik => after[ik].DeviceId == old.DeviceId && old.LogicalNumber is not null && after[ik].LogicalNumber == old.LogicalNumber);
            if (match is null)
            {
                continue;
            }

            changes.Add(new CashUnitChange(CashUnitChangeKind.Replaced, old.DeviceId, after[match].CashUnitId, old, after[match], null, Undetermined));
            removed.Remove(rk);
            inserted.Remove(match);
        }

        changes.AddRange(removed.Select(k => new CashUnitChange(CashUnitChangeKind.Removed, before[k].DeviceId, before[k].CashUnitId, before[k], null, null, Undetermined)));
        changes.AddRange(inserted.Select(k => new CashUnitChange(CashUnitChangeKind.Inserted, after[k].DeviceId, after[k].CashUnitId, null, after[k], null, Undetermined)));

        foreach (var key in before.Keys.Intersect(after.Keys))
        {
            var a = before[key];
            var b = after[key];
            if (a.Configuration != b.Configuration)
            {
                changes.Add(new CashUnitChange(CashUnitChangeKind.Reconfigured, b.DeviceId, b.CashUnitId, a, b, null, Undetermined));
                continue; // a reconfigured unit's counts are not comparable
            }

            if (a.Status != b.Status)
            {
                changes.Add(new CashUnitChange(CashUnitChangeKind.StatusChanged, b.DeviceId, b.CashUnitId, a, b, null, Undetermined));
                var kind = b.Status switch
                {
                    CashState.Low => (CashUnitChangeKind?)CashUnitChangeKind.Low,
                    CashState.Empty => CashUnitChangeKind.Empty,
                    CashState.Full => CashUnitChangeKind.Full,
                    CashState.Inoperative or CashState.Missing or CashState.Manipulated => CashUnitChangeKind.Unavailable,
                    _ => null,
                };
                if (kind is { } k)
                {
                    changes.Add(new CashUnitChange(k, b.DeviceId, b.CashUnitId, a, b, null, Undetermined));
                }
            }

            // Counts are compared only when both sides reported one with usable quality. Unknown to a number is "now known", not an increase.
            if (a.NoteCount is { } x && b.NoteCount is { } y && Usable(a) && Usable(b) && x != y)
            {
                changes.Add(new CashUnitChange(y > x ? CashUnitChangeKind.CountIncreased : CashUnitChangeKind.CountDecreased, b.DeviceId, b.CashUnitId, a, b, y - x, Undetermined));
            }

            if (Usable(a) && Usable(b))
            {
                changes.AddRange(NoteTypeChanges(a, b));
                if (PhysicalSignature(a) != PhysicalSignature(b))
                {
                    changes.Add(new CashUnitChange(CashUnitChangeKind.PhysicalUnitsChanged, b.DeviceId, b.CashUnitId, a, b, null, Undetermined));
                }
            }
        }

        return changes;
    }

    /// <summary>
    /// Per note type changes of a note number list. A note id present on one side only is "now known" or "no longer listed", not a count of zero: it is
    /// reported with a delta only when both sides list it.
    /// </summary>
    private static IEnumerable<CashUnitChange> NoteTypeChanges(CashUnitObservation a, CashUnitObservation b)
    {
        var before = a.Counters.Where(c => c.NoteId is not null).GroupBy(c => c.NoteId!.Value).ToDictionary(g => g.Key, g => g.First());
        foreach (var c in b.Counters.Where(c => c.NoteId is not null))
        {
            if (before.TryGetValue(c.NoteId!.Value, out var prev) && prev.Count != c.Count && prev.Count <= int.MaxValue && c.Count <= int.MaxValue)
            {
                yield return new CashUnitChange(CashUnitChangeKind.NoteTypeCountChanged, b.DeviceId, b.CashUnitId, a, b, (int)(c.Count - prev.Count), Undetermined, c);
            }
        }
    }

    private static string PhysicalSignature(CashUnitObservation o) =>
        string.Join(";", o.PhysicalUnits.Select(p => $"{p.PhysicalUnitId}/{p.PositionName}/{p.RawStatus}"));

    private static bool Usable(CashUnitObservation o) => o.DataQuality is CashDataQuality.Reported or CashDataQuality.Verified or CashDataQuality.Partial;
}

/// <summary>
/// Whether a transaction outcome was confirmed by something other than counter arithmetic. The Agent cannot confirm one: it is monitoring-only and does
/// not see the host's transaction record, so this is NotVerified unless an operator-supplied record says otherwise.
/// </summary>
public enum VerifiedTransactionOutcome
{
    NotVerified = 0,
    ConfirmedByOperator,
}

public sealed record ObservedCounterDelta(string DeviceId, string CashUnitId, string? Currency, long? Denomination, int Before, int After, int Delta, CashDataQuality DataQuality)
{
    /// <summary>Delta times face value in minor-unit-free integers, or null when the denomination or currency is not known.</summary>
    public long? ValueDelta => Denomination is { } d && Currency is not null ? Delta * d : null;
}

public sealed record CashReconciliationReport(
    DateTimeOffset BeforeUtc,
    DateTimeOffset AfterUtc,
    IReadOnlyList<ObservedCounterDelta> Deltas,
    IReadOnlyList<string> UnitsNotComparable,
    VerifiedTransactionOutcome Outcome,
    IReadOnlyList<string> Caveats);

public static class CashReconciler
{
    public static readonly IReadOnlyList<string> StandardCaveats =
    [
        "Observed counter deltas are arithmetic on two reported counts. They are not a transaction amount.",
        "A change can come from rejected or retracted notes, recycling, a cash-unit transfer, a counter adjustment, a replenishment or an application rule the Agent cannot see.",
        "The Agent is monitoring-only and cannot confirm a transaction outcome. Outcome stays NotVerified unless an operator supplies a confirmation.",
        "CDM and CIM counters are never netted against each other here: their relationship is not established.",
    ];

    public static CashReconciliationReport Reconcile(IReadOnlyList<CashUnitObservation> before, IReadOnlyList<CashUnitObservation> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var deltas = new List<ObservedCounterDelta>();
        var notComparable = new List<string>();
        var b = before.GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.First());
        foreach (var a in after.GroupBy(o => o.Key).Select(g => g.First()))
        {
            if (!b.TryGetValue(a.Key, out var prev))
            {
                notComparable.Add($"{a.Key}: not present before");
                continue;
            }

            if (prev.Configuration != a.Configuration)
            {
                notComparable.Add($"{a.Key}: identity or configuration changed");
                continue;
            }

            if (prev.NoteCount is not { } x || a.NoteCount is not { } y)
            {
                notComparable.Add($"{a.Key}: count not reported");
                continue;
            }

            if (prev.DataQuality is CashDataQuality.Unknown or CashDataQuality.Unsupported || a.DataQuality is CashDataQuality.Unknown or CashDataQuality.Unsupported)
            {
                notComparable.Add($"{a.Key}: data quality {prev.DataQuality}/{a.DataQuality}");
                continue;
            }

            if (x != y)
            {
                deltas.Add(new ObservedCounterDelta(a.DeviceId, a.CashUnitId, a.Currency, a.Denomination, x, y, y - x, (CashDataQuality)Math.Min((int)prev.DataQuality, (int)a.DataQuality)));
            }
        }

        notComparable.AddRange(b.Keys.Except(after.Select(o => o.Key)).Select(k => $"{k}: not present after"));
        var beforeUtc = before.Count == 0 ? DateTimeOffset.MinValue : before.Max(o => o.CapturedUtc);
        var afterUtc = after.Count == 0 ? DateTimeOffset.MinValue : after.Max(o => o.CapturedUtc);
        return new CashReconciliationReport(beforeUtc, afterUtc, deltas, notComparable, VerifiedTransactionOutcome.NotVerified, StandardCaveats);
    }
}
