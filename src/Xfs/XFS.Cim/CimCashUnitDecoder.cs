using System.Globalization;
using System.Text;

namespace Atm360.Xfs.Cim;

/// <summary>A pack-1 sequential structure layout whose pointer fields follow the pointer size of the stack being read.</summary>
internal sealed class CimStruct
{
    private readonly Dictionary<string, (int Offset, int Size)> _fields = [];

    private CimStruct(int pointerSize, IEnumerable<(string Name, int Size)> fields)
    {
        PointerSize = pointerSize;
        var offset = 0;
        foreach (var (name, size) in fields)
        {
            var actual = size == Ptr ? pointerSize : size;
            _fields[name] = (offset, actual);
            offset += actual;
        }

        Size = offset;
    }

    public const int Ptr = -1;

    public int PointerSize { get; }

    public int Size { get; }

    public (int Offset, int Size) this[string name] => _fields[name];

    public static CimStruct CashInfo(int p) => new(p, [("usCount", 2), ("lppCashIn", Ptr)]);

    public static CimStruct CashIn(int p) => new(p,
    [
        ("usNumber", 2), ("fwType", 4), ("fwItemType", 4), ("cUnitID", 5), ("cCurrencyID", 3), ("ulValues", 4), ("ulCashInCount", 4), ("ulCount", 4),
        ("ulMaximum", 4), ("usStatus", 2), ("bAppLock", 4), ("lpNoteNumberList", Ptr), ("usNumPhysicalCUs", 2), ("lppPhysical", Ptr), ("lpszExtra", Ptr),
        ("lpusNoteIDs", Ptr), ("usCDMType", 2), ("lpszCashUnitName", Ptr), ("ulInitialCount", 4), ("ulDispensedCount", 4), ("ulPresentedCount", 4),
        ("ulRetractedCount", 4), ("ulRejectCount", 4), ("ulMinimum", 4),
    ]);

    public static CimStruct PhysicalCu(int p) => new(p,
    [
        ("lpPhysicalPositionName", Ptr), ("cUnitID", 5), ("ulCashInCount", 4), ("ulCount", 4), ("ulMaximum", 4), ("usPStatus", 2), ("bHardwareSensors", 4),
        ("lpszExtra", Ptr), ("ulInitialCount", 4), ("ulDispensedCount", 4), ("ulPresentedCount", 4), ("ulRetractedCount", 4), ("ulRejectCount", 4),
    ]);

    public static CimStruct NoteNumberList(int p) => new(p, [("usNumOfNoteNumbers", 2), ("lppNoteNumber", Ptr)]);

    public static CimStruct NoteNumber(int p) => new(p, [("usNoteID", 2), ("ulCount", 4)]);

    public static CimStruct NoteTypeList(int p) => new(p, [("usNumOfNoteTypes", 2), ("lppNoteTypes", Ptr)]);

    public static CimStruct NoteType(int p) => new(p, [("usNoteID", 2), ("cCurrencyID", 3), ("ulValues", 4), ("usRelease", 2), ("bConfigured", 4)]);
}

/// <summary>A structure copied out of native memory at exactly its layout size.</summary>
internal sealed class CimBlock(CimStruct layout, byte[] bytes)
{
    public ushort U16(string f) => BitConverter.ToUInt16(bytes, layout[f].Offset);

    public uint U32(string f) => BitConverter.ToUInt32(bytes, layout[f].Offset);

    public int I32(string f) => BitConverter.ToInt32(bytes, layout[f].Offset);

    public nint Ptr(string f)
    {
        var (offset, size) = layout[f];
        return size == 4 ? (nint)BitConverter.ToUInt32(bytes, offset) : (nint)BitConverter.ToInt64(bytes, offset);
    }

    public string Chars(string f)
    {
        var (offset, size) = layout[f];
        var end = Array.IndexOf(bytes, (byte)0, offset, size);
        var length = (end < 0 ? offset + size : end) - offset;
        return Encoding.ASCII.GetString(bytes, offset, length).Trim();
    }

    public bool CharsPrintable(string f)
    {
        var (offset, size) = layout[f];
        for (var i = offset; i < offset + size; i++)
        {
            if (bytes[i] != 0 && (bytes[i] < 0x20 || bytes[i] > 0x7E))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Decodes the WFS_INF_CIM_CASH_UNIT_INFO result (CWA 16926-15:2022 5.3) from native memory. Every structure is copied at its exact layout size after the
/// probe confirmed those bytes are readable; every count is bounded; nothing is followed that the probe does not confirm. A value that cannot be read is
/// left out and a diagnostic says why: a missing value is never replaced by zero. Read only: this class cannot send anything to the device.
/// </summary>
public sealed class CimCashUnitDecoder(INativeMemory memory, CimDecodeLimits? limits = null)
{
    private readonly CimDecodeLimits _limits = limits ?? CimDecodeLimits.Default;
    private readonly int _p = memory.PointerSize;

    public CimCashUnitList Decode(nint root)
    {
        var diagnostics = new List<string>();
        var info = CimStruct.CashInfo(_p);
        if (!TryBlock(root, info, "$ (WFSCIMCASHINFO)", diagnostics, out var rb))
        {
            return new CimCashUnitList(0, [], diagnostics, false);
        }

        var declared = rb.U16("usCount");
        var count = (int)declared;
        if (count > _limits.MaxUnits)
        {
            diagnostics.Add($"$.usCount {declared} exceeds the limit {_limits.MaxUnits}; only the first {_limits.MaxUnits} are read.");
            count = _limits.MaxUnits;
        }

        var units = new List<CimLogicalUnitRaw>();
        var table = rb.Ptr("lppCashIn");
        if (count == 0)
        {
            return new CimCashUnitList(declared, units, diagnostics, true);
        }

        var pointers = ReadPointerTable(table, count, "$.lppCashIn", diagnostics);
        for (var i = 0; i < pointers.Count; i++)
        {
            var unit = DecodeUnit(pointers[i], $"$.lppCashIn[{i}]", diagnostics);
            if (unit is not null)
            {
                units.Add(unit);
            }
        }

        return new CimCashUnitList(declared, units, diagnostics, true);
    }

    /// <summary>Decodes one WFSCIMCASHIN (also used for the event payloads that carry lpCashUnit). Null when the structure cannot be read.</summary>
    public CimLogicalUnitRaw? DecodeUnit(nint address, string path, List<string>? sink = null)
    {
        var diagnostics = sink ?? [];
        var layout = CimStruct.CashIn(_p);
        if (!TryBlock(address, layout, $"{path} (WFSCIMCASHIN)", diagnostics, out var b))
        {
            return null;
        }

        var local = new List<string>();
        var unitId = b.Chars("cUnitID");
        var currency = b.Chars("cCurrencyID");
        var fwType = b.U32("fwType");
        var fwItemType = b.U32("fwItemType");
        var status = b.U16("usStatus");
        var numPhysical = b.U16("usNumPhysicalCUs");

        var plausible = true;
        void Fail(string message)
        {
            plausible = false;
            local.Add(message);
        }

        // CWA 16926-15:2022 5.3 ranges. A failure keeps the raw values and withholds the unit from counting; it never changes the layout.
        if (fwType is < 1 or > 6)
        {
            Fail($"fwType {fwType} is outside 1..6.");
        }

        if (fwItemType > 255)
        {
            Fail($"fwItemType {fwItemType} is outside 0..255.");
        }

        if (status > 9)
        {
            Fail($"usStatus {status} is outside 0..9.");
        }

        if (!b.CharsPrintable("cUnitID") || !b.CharsPrintable("cCurrencyID"))
        {
            Fail("cUnitID or cCurrencyID holds non-printable bytes.");
        }

        if (numPhysical > _limits.MaxPhysicalPerUnit)
        {
            Fail($"usNumPhysicalCUs {numPhysical} exceeds the limit {_limits.MaxPhysicalPerUnit}.");
        }

        var notes = new List<CimNoteNumber>();
        var listPtr = b.Ptr("lpNoteNumberList");
        var listPresent = listPtr != 0;
        if (listPresent && plausible)
        {
            ReadNoteList(listPtr, path, notes, local);
        }

        var physical = new List<CimPhysicalUnitRaw>();
        if (plausible && numPhysical > 0)
        {
            var table = b.Ptr("lppPhysical");
            if (table == 0)
            {
                local.Add($"{path}.lppPhysical is null although usNumPhysicalCUs is {numPhysical}.");
            }
            else
            {
                var pointers = ReadPointerTable(table, numPhysical, $"{path}.lppPhysical", local);
                for (var i = 0; i < pointers.Count; i++)
                {
                    var phcu = DecodePhysical(pointers[i], $"{path}.lppPhysical[{i}]", local);
                    if (phcu is not null)
                    {
                        physical.Add(phcu);
                    }
                }
            }
        }

        var noteIds = plausible ? ReadU16ZeroTerminated(b.Ptr("lpusNoteIDs"), $"{path}.lpusNoteIDs", local) : [];
        var name = plausible ? ReadString(b.Ptr("lpszCashUnitName"), $"{path}.lpszCashUnitName", local) : null;
        var extra = plausible ? ReadMultiString(b.Ptr("lpszExtra"), $"{path}.lpszExtra", local) : new Dictionary<string, string>();

        var raw = new Dictionary<string, long>
        {
            ["usNumber"] = b.U16("usNumber"), ["fwType"] = fwType, ["fwItemType"] = fwItemType, ["ulValues"] = b.U32("ulValues"),
            ["ulCashInCount"] = b.U32("ulCashInCount"), ["ulCount"] = b.U32("ulCount"), ["ulMaximum"] = b.U32("ulMaximum"), ["usStatus"] = status,
            ["bAppLock"] = b.I32("bAppLock"), ["usNumPhysicalCUs"] = numPhysical, ["usCDMType"] = b.U16("usCDMType"), ["ulInitialCount"] = b.U32("ulInitialCount"),
            ["ulDispensedCount"] = b.U32("ulDispensedCount"), ["ulPresentedCount"] = b.U32("ulPresentedCount"), ["ulRetractedCount"] = b.U32("ulRetractedCount"),
            ["ulRejectCount"] = b.U32("ulRejectCount"), ["ulMinimum"] = b.U32("ulMinimum"),
        };

        diagnostics.AddRange(local.Select(m => $"{path}: {m}"));
        return new CimLogicalUnitRaw
        {
            Number = b.U16("usNumber"),
            FwType = fwType,
            FwItemType = fwItemType,
            UnitId = unitId,
            CurrencyId = currency,
            Values = b.U32("ulValues"),
            CashInCount = b.U32("ulCashInCount"),
            Count = b.U32("ulCount"),
            Maximum = b.U32("ulMaximum"),
            Status = status,
            AppLock = b.I32("bAppLock") != 0,
            NoteListPresent = listPresent,
            Notes = notes,
            NoteIds = noteIds,
            DeclaredPhysicalCount = numPhysical,
            Physical = physical,
            CdmType = b.U16("usCDMType"),
            Name = name,
            InitialCount = b.U32("ulInitialCount"),
            DispensedCount = b.U32("ulDispensedCount"),
            PresentedCount = b.U32("ulPresentedCount"),
            RetractedCount = b.U32("ulRetractedCount"),
            RejectCount = b.U32("ulRejectCount"),
            Minimum = b.U32("ulMinimum"),
            Extra = extra,
            Plausible = plausible,
            Diagnostics = local,
            RawFields = raw,
        };
    }

    /// <summary>Decodes the WFS_INF_CIM_BANKNOTE_TYPES result (CWA 16926-15:2022 5.6).</summary>
    public CimNoteTypeList DecodeNoteTypes(nint root)
    {
        var diagnostics = new List<string>();
        var types = new List<CimNoteType>();
        var listLayout = CimStruct.NoteTypeList(_p);
        if (!TryBlock(root, listLayout, "$ (WFSCIMNOTETYPELIST)", diagnostics, out var lb))
        {
            return new CimNoteTypeList(types, diagnostics);
        }

        var count = (int)lb.U16("usNumOfNoteTypes");
        if (count > _limits.MaxNoteEntries)
        {
            diagnostics.Add($"$.usNumOfNoteTypes {count} exceeds the limit {_limits.MaxNoteEntries}; only the first {_limits.MaxNoteEntries} are read.");
            count = _limits.MaxNoteEntries;
        }

        var typeLayout = CimStruct.NoteType(_p);
        var pointers = count == 0 ? [] : ReadPointerTable(lb.Ptr("lppNoteTypes"), count, "$.lppNoteTypes", diagnostics);
        for (var i = 0; i < pointers.Count; i++)
        {
            if (TryBlock(pointers[i], typeLayout, $"$.lppNoteTypes[{i}] (WFSCIMNOTETYPE)", diagnostics, out var tb))
            {
                types.Add(new CimNoteType(tb.U16("usNoteID"), tb.Chars("cCurrencyID"), tb.U32("ulValues"), tb.U16("usRelease"), tb.I32("bConfigured") != 0));
            }
        }

        return new CimNoteTypeList(types, diagnostics);
    }

    private CimPhysicalUnitRaw? DecodePhysical(nint address, string path, List<string> diagnostics)
    {
        if (!TryBlock(address, CimStruct.PhysicalCu(_p), $"{path} (WFSCIMPHCU)", diagnostics, out var b))
        {
            return null;
        }

        return new CimPhysicalUnitRaw
        {
            PositionName = ReadString(b.Ptr("lpPhysicalPositionName"), $"{path}.lpPhysicalPositionName", diagnostics),
            UnitId = b.Chars("cUnitID"),
            CashInCount = b.U32("ulCashInCount"),
            Count = b.U32("ulCount"),
            Maximum = b.U32("ulMaximum"),
            Status = b.U16("usPStatus"),
            HardwareSensors = b.I32("bHardwareSensors") != 0,
            InitialCount = b.U32("ulInitialCount"),
            DispensedCount = b.U32("ulDispensedCount"),
            PresentedCount = b.U32("ulPresentedCount"),
            RetractedCount = b.U32("ulRetractedCount"),
            RejectCount = b.U32("ulRejectCount"),
            Extra = ReadMultiString(b.Ptr("lpszExtra"), $"{path}.lpszExtra", diagnostics),
        };
    }

    private void ReadNoteList(nint address, string path, List<CimNoteNumber> notes, List<string> diagnostics)
    {
        if (!TryBlock(address, CimStruct.NoteNumberList(_p), $"{path}.lpNoteNumberList (WFSCIMNOTENUMBERLIST)", diagnostics, out var lb))
        {
            return;
        }

        var count = (int)lb.U16("usNumOfNoteNumbers");
        if (count > _limits.MaxNoteEntries)
        {
            diagnostics.Add($"{path}.lpNoteNumberList.usNumOfNoteNumbers {count} exceeds the limit {_limits.MaxNoteEntries}; only the first {_limits.MaxNoteEntries} are read.");
            count = _limits.MaxNoteEntries;
        }

        if (count == 0)
        {
            return;
        }

        var pointers = ReadPointerTable(lb.Ptr("lppNoteNumber"), count, $"{path}.lpNoteNumberList.lppNoteNumber", diagnostics);
        var layout = CimStruct.NoteNumber(_p);
        for (var i = 0; i < pointers.Count; i++)
        {
            if (TryBlock(pointers[i], layout, $"{path}.lpNoteNumberList.lppNoteNumber[{i}] (WFSCIMNOTENUMBER)", diagnostics, out var nb))
            {
                notes.Add(new CimNoteNumber(nb.U16("usNoteID"), nb.U32("ulCount")));
            }
        }
    }

    private List<nint> ReadPointerTable(nint table, int count, string path, List<string> diagnostics)
    {
        var result = new List<nint>();
        if (table == 0)
        {
            diagnostics.Add($"{path} is null although {count} entries were declared.");
            return result;
        }

        var wanted = count * _p;
        var readable = memory.ReadableBytes(table, wanted);
        if (readable < _p)
        {
            diagnostics.Add($"{path}: the pointer table is not readable.");
            return result;
        }

        var usable = Math.Min(readable / _p, count);
        if (usable < count)
        {
            diagnostics.Add($"{path}: only {usable} of {count} pointer table entries are readable.");
        }

        var bytes = new byte[usable * _p];
        memory.Copy(table, bytes, bytes.Length);
        for (var i = 0; i < usable; i++)
        {
            var p = _p == 4 ? (nint)BitConverter.ToUInt32(bytes, i * 4) : (nint)BitConverter.ToInt64(bytes, i * 8);
            if (p == 0)
            {
                diagnostics.Add($"{path}[{i}] is a null pointer; skipped.");
                continue;
            }

            result.Add(p);
        }

        return result;
    }

    private bool TryBlock(nint address, CimStruct layout, string path, List<string> diagnostics, out CimBlock block)
    {
        block = null!;
        if (address == 0)
        {
            diagnostics.Add($"{path}: null pointer.");
            return false;
        }

        var readable = memory.ReadableBytes(address, layout.Size);
        if (readable < layout.Size)
        {
            diagnostics.Add($"{path}: {readable} of {layout.Size} bytes are readable; not decoded.");
            return false;
        }

        var bytes = new byte[layout.Size];
        memory.Copy(address, bytes, layout.Size);
        block = new CimBlock(layout, bytes);
        return true;
    }

    private string? ReadString(nint address, string path, List<string> diagnostics)
    {
        if (address == 0)
        {
            return null;
        }

        var max = _limits.MaxStringChars + 1;
        var readable = memory.ReadableBytes(address, max);
        if (readable <= 0)
        {
            diagnostics.Add($"{path}: the string is not readable.");
            return null;
        }

        var bytes = new byte[readable];
        memory.Copy(address, bytes, readable);
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0)
        {
            diagnostics.Add($"{path}: no terminator within {readable} readable bytes; not used.");
            return null;
        }

        for (var i = 0; i < end; i++)
        {
            if (bytes[i] is < 0x20 or > 0x7E)
            {
                diagnostics.Add($"{path}: the string holds non-printable bytes; not used.");
                return null;
            }
        }

        return Encoding.ASCII.GetString(bytes, 0, end);
    }

    private Dictionary<string, string> ReadMultiString(nint address, string path, List<string> diagnostics)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address == 0)
        {
            return result;
        }

        var readable = memory.ReadableBytes(address, _limits.MaxExtraBytes);
        if (readable <= 0)
        {
            diagnostics.Add($"{path}: the extra list is not readable.");
            return result;
        }

        var bytes = new byte[readable];
        memory.Copy(address, bytes, readable);
        var start = 0;
        while (start < bytes.Length && bytes[start] != 0)
        {
            var end = Array.IndexOf(bytes, (byte)0, start);
            if (end < 0)
            {
                diagnostics.Add($"{path}: the extra list is not terminated within {readable} readable bytes; the rest is dropped.");
                break;
            }

            var entry = Encoding.ASCII.GetString(bytes, start, end - start);
            var eq = entry.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                result[entry[..eq]] = entry[(eq + 1)..];
            }

            start = end + 1;
        }

        return result;
    }

    private List<ushort> ReadU16ZeroTerminated(nint address, string path, List<string> diagnostics)
    {
        var result = new List<ushort>();
        if (address == 0)
        {
            return result;
        }

        var max = (_limits.MaxNoteEntries + 1) * 2;
        var readable = memory.ReadableBytes(address, max) / 2 * 2;
        if (readable < 2)
        {
            diagnostics.Add($"{path}: the id list is not readable.");
            return result;
        }

        var bytes = new byte[readable];
        memory.Copy(address, bytes, readable);
        for (var i = 0; i < readable; i += 2)
        {
            var v = BitConverter.ToUInt16(bytes, i);
            if (v == 0)
            {
                return result;
            }

            result.Add(v);
        }

        diagnostics.Add($"{path}: no zero terminator within {readable / 2} readable entries; the list may be truncated.");
        return result;
    }

    internal static string Invariant(long v) => v.ToString(CultureInfo.InvariantCulture);
}
