using Atm360.Xfs;
using Atm360.Xfs.Cim;

namespace Atm360.Devices.Xfs;

/// <summary>
/// Turns the raw CIM structures into the vendor-neutral, null-preserving <see cref="CashAcceptorUnit"/>. The null rules come from CWA 16926-15:2022 5.3:
/// ulValues 0 means "mixed or not applicable" (no denomination); usStatus NOVAL (7) means the values are not available (no count); and ulCount of a retract unit
/// (fwType 4) counts retract operations, not items. Nothing is estimated, defaulted to zero or inferred from another unit.
/// </summary>
public static class CimCashUnitMapper
{
    public static CashState MapStatus(int raw) => raw switch
    {
        0 => CashState.Ok,
        1 => CashState.Full,
        2 => CashState.High,
        3 => CashState.Low,
        4 => CashState.Empty,
        5 => CashState.Inoperative,
        6 => CashState.Missing,
        9 => CashState.Manipulated,
        _ => CashState.Unknown,   // 7 NOVAL, 8 NOREF and anything outside 0..9: not known, never guessed
    };

    public static CassetteType MapType(long fwType, int cdmType) => fwType switch
    {
        1 => CassetteType.Recycle,
        2 => CassetteType.Deposit,
        4 => CassetteType.Retract,
        5 => CassetteType.Reject,
        6 => cdmType switch
        {
            2 => CassetteType.Reject,
            3 => CassetteType.Dispense,
            4 or 5 => CassetteType.Coin,
            6 => CassetteType.Retract,
            12 => CassetteType.Recycle,
            _ => CassetteType.Unknown,
        },
        _ => CassetteType.Unknown,   // 3 replenishment container and anything else: structural type only, not a claim about notes
    };

    public static IReadOnlyList<CashAcceptorUnit> Map(CimCashUnitList list, CimNoteTypeList? noteTypes, CimOptions options)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(options);
        var result = new List<CashAcceptorUnit>(list.Units.Count);
        foreach (var raw in list.Units)
        {
            result.Add(MapUnit(raw, noteTypes, options));
        }

        return result;
    }

    public static CashAcceptorUnit MapUnit(CimLogicalUnitRaw raw, CimNoteTypeList? noteTypes, CimOptions options)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(options);
        var diagnostics = new List<string>(raw.Diagnostics);
        if (!raw.Plausible)
        {
            return new CashAcceptorUnit
            {
                LogicalNumber = raw.Number,
                RawType = (int)Math.Min(raw.FwType, int.MaxValue),
                RawStatus = raw.Status,
                Decoded = false,
                DataQuality = CashDataQuality.Unsupported,
                Diagnostics = diagnostics,
                RawFields = raw.RawFields,
            };
        }

        var status = (int)raw.Status;
        var noValues = status == 7;                       // WFS_CIM_STATCUNOVAL
        var isRetract = raw.FwType == 4;                  // WFS_CIM_TYPERETRACTCASSETTE
        var currency = raw.CurrencyId.Length == 3 && raw.CurrencyId.All(char.IsAsciiLetter) ? raw.CurrencyId.ToUpperInvariant() : null;
        long? denomination = raw.Values > 0 ? raw.Values : null;

        int? noteCount = null;
        if (!noValues && !isRetract)
        {
            if (raw.Count <= int.MaxValue)
            {
                noteCount = (int)raw.Count;
            }
            else
            {
                diagnostics.Add($"ulCount {raw.Count} does not fit a signed 32-bit count; not published.");
            }
        }

        var counters = new List<DenominationCounter>();
        if (denomination is not null && noteCount is { } n)
        {
            counters.Add(new DenominationCounter(null, currency, denomination, n, DenominationCounter.UnitValue));
        }

        if (!noValues && !isRetract)
        {
            var known = noteTypes?.Types.GroupBy(t => t.NoteId).ToDictionary(g => g.Key, g => g.First());
            foreach (var note in raw.Notes)
            {
                if (known is not null && known.TryGetValue(note.NoteId, out var type))
                {
                    var cur = type.CurrencyId.Length == 3 ? type.CurrencyId.ToUpperInvariant() : null;
                    counters.Add(new DenominationCounter(note.NoteId, cur, type.Values > 0 ? type.Values : null, note.Count, DenominationCounter.NoteNumberListWithBanknoteTypes));
                }
                else
                {
                    counters.Add(new DenominationCounter(note.NoteId, null, null, note.Count, DenominationCounter.NoteNumberList));
                }
            }
        }

        var physical = new List<CashAcceptorPhysicalUnit>(raw.Physical.Count);
        foreach (var p in raw.Physical)
        {
            physical.Add(new CashAcceptorPhysicalUnit
            {
                PhysicalUnitId = string.IsNullOrWhiteSpace(p.UnitId) ? null : p.UnitId,
                PositionName = p.PositionName,
                NoteCount = p.Status == 7 || p.Count > int.MaxValue ? null : (int)p.Count,
                RawStatus = p.Status,
                StatusLabel = CimLabels.Status(p.Status),
                Status = MapStatus(p.Status),
            });
        }

        var logicalNumber = (int)raw.Number;
        var physicalId = string.IsNullOrWhiteSpace(raw.UnitId) ? null : raw.UnitId;
        var quality = noteCount is null && denomination is null ? CashDataQuality.Partial : CashDataQuality.Reported;
        var confirmation = Confirm(options, logicalNumber, physicalId, currency, denomination, diagnostics);
        return new CashAcceptorUnit
        {
            LogicalNumber = logicalNumber,
            PhysicalUnitId = physicalId,
            RawType = (int)raw.FwType,
            TypeLabel = CimLabels.Type(raw.FwType),
            UnitType = MapType(raw.FwType, raw.CdmType),
            RawCdmType = raw.FwType == 6 ? raw.CdmType : null,
            CdmTypeLabel = raw.FwType == 6 ? CimLabels.CdmType(raw.CdmType) : null,
            RawStatus = status,
            StatusLabel = CimLabels.Status(status),
            Status = MapStatus(status),
            Currency = currency,
            Denomination = denomination,
            NoteCount = noteCount,
            Minimum = raw.Minimum > 0 && raw.Minimum <= int.MaxValue ? (int)raw.Minimum : null,
            Name = raw.Name,
            AppLock = raw.AppLock,
            Counters = counters,
            PhysicalUnits = physical,
            Decoded = true,
            DataQuality = confirmation ? CashDataQuality.Verified : quality,
            Diagnostics = diagnostics,
            RawFields = raw.RawFields,
        };
    }

    private static bool Confirm(CimOptions options, int logicalNumber, string? physicalId, string? currency, long? denomination, List<string> diagnostics)
    {
        var entry = options.ConfirmedUnits.FirstOrDefault(c => c.LogicalNumber == logicalNumber);
        if (entry is null)
        {
            return false;
        }

        var mismatch = new List<string>();
        if (entry.PhysicalUnitId is not null && !string.Equals(entry.PhysicalUnitId, physicalId, StringComparison.Ordinal))
        {
            mismatch.Add($"physical id {physicalId ?? "null"} (confirmed {entry.PhysicalUnitId})");
        }

        if (entry.Currency is not null && !string.Equals(entry.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            mismatch.Add($"currency {currency ?? "null"} (confirmed {entry.Currency})");
        }

        if (entry.Denomination is not null && entry.Denomination != denomination)
        {
            mismatch.Add($"denomination {denomination?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"} (confirmed {entry.Denomination})");
        }

        if (mismatch.Count == 0)
        {
            return true;
        }

        diagnostics.Add($"The operator confirmation for logical unit {logicalNumber} does not match what was read ({string.Join("; ", mismatch)}); the unit stays unverified.");
        return false;
    }
}

public sealed record CimUnitsRead(bool Reported, IReadOnlyList<CashAcceptorUnit> Units, IReadOnlyList<string> Diagnostics);

/// <summary>
/// Reads WFS_INF_CIM_CASH_UNIT_INFO (1303) and, cached, WFS_INF_CIM_BANKNOTE_TYPES (1306) through an <see cref="IXfsSession"/>. Both are information queries
/// (WFSGetInfo); this class has no way to send a command. A category the service refuses is not asked again until the retry time has passed.
/// </summary>
public sealed class CimUnitsReader
{
    private readonly object _gate = new();
    private DateTimeOffset _unitsRetryAt = DateTimeOffset.MinValue;
    private DateTimeOffset _typesRetryAt = DateTimeOffset.MinValue;
    private CimNoteTypeList? _types;
    private DateTimeOffset _typesReadAt = DateTimeOffset.MinValue;

    public async Task<CimUnitsRead> ReadAsync(IXfsSession session, TranslationContext ctx, TimeSpan? timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(ctx);
        var options = ctx.Policy.Cim;
        var now = ctx.Time.GetUtcNow();
        lock (_gate)
        {
            if (now < _unitsRetryAt)
            {
                return new CimUnitsRead(false, [], [$"The service did not answer category {CimIds.InfCashUnitInfo}; not asked again until {_unitsRetryAt:u}."]);
            }
        }

        var diagnostics = new List<string>();
        CimCashUnitList list;
        try
        {
            list = await session.GetInfoAsync(CimIds.InfCashUnitInfo, null,
                (scoped in XfsResultView v) => v.Buffer == 0 ? new CimCashUnitList(0, [], ["The result carried no buffer."], false) : new CimCashUnitDecoder(ctx.Memory).Decode(v.Buffer),
                timeout, ct).ConfigureAwait(false);
        }
        catch (XfsProtocolException ex) when (ex.ResultCode is (int)XfsResultCode.InvalidCategory or (int)XfsResultCode.UnsupportedCategory)
        {
            lock (_gate)
            {
                _unitsRetryAt = now + options.UnsupportedRetry;
            }

            return new CimUnitsRead(false, [], [$"The service answered {ex.ResultCode} to category {CimIds.InfCashUnitInfo}: cash units are not reported by this service."]);
        }
        catch (XfsException ex) when (ex.Kind is XfsErrorKind.Protocol or XfsErrorKind.DeviceFault or XfsErrorKind.Transient)
        {
            return new CimUnitsRead(false, [], [$"The cash-unit read failed ({ex.Kind}, result {ex.ResultCode}); cash is unknown, not zero."]);
        }

        diagnostics.AddRange(list.Diagnostics);
        if (!list.RootReadable)
        {
            return new CimUnitsRead(false, [], diagnostics);
        }

        var types = options.ReadNoteTypes ? await ReadNoteTypesAsync(session, ctx, timeout, ct, diagnostics).ConfigureAwait(false) : null;
        var units = CimCashUnitMapper.Map(list, types, options);
        if (list.DeclaredCount != units.Count)
        {
            diagnostics.Add($"usCount declared {list.DeclaredCount} units; {units.Count} were decoded.");
        }

        return new CimUnitsRead(true, units, diagnostics);
    }

    private async Task<CimNoteTypeList?> ReadNoteTypesAsync(IXfsSession session, TranslationContext ctx, TimeSpan? timeout, CancellationToken ct, List<string> diagnostics)
    {
        var options = ctx.Policy.Cim;
        var now = ctx.Time.GetUtcNow();
        lock (_gate)
        {
            if (_types is not null && now - _typesReadAt < options.CacheNoteTypes)
            {
                return _types;
            }

            if (now < _typesRetryAt)
            {
                return _types;
            }
        }

        try
        {
            var types = await session.GetInfoAsync(CimIds.InfBanknoteTypes, null,
                (scoped in XfsResultView v) => v.Buffer == 0 ? new CimNoteTypeList([], ["The result carried no buffer."]) : new CimCashUnitDecoder(ctx.Memory).DecodeNoteTypes(v.Buffer),
                timeout, ct).ConfigureAwait(false);
            lock (_gate)
            {
                _types = types;
                _typesReadAt = now;
            }

            diagnostics.AddRange(types.Diagnostics.Select(d => $"banknote types: {d}"));
            return types;
        }
        catch (XfsException ex) when (ex.Kind is XfsErrorKind.Protocol or XfsErrorKind.DeviceFault or XfsErrorKind.Transient)
        {
            lock (_gate)
            {
                _typesRetryAt = now + options.UnsupportedRetry;
            }

            diagnostics.Add($"Banknote types were not read ({ex.Kind}, result {ex.ResultCode}); note ids keep no face value.");
            return _types;
        }
    }
}
