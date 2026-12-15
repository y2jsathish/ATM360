using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// CIM cash-unit definitions supplied by the lab from the installed XFS headers (for example the DN ProBase XFSCIM.H). The Explorer ships NO category
/// number and NO structure layout of its own: a CEN/XFS constant or layout that was not read from a header or a vendor document is not to be trusted
/// on a bank ATM. Until a definitions file with <see cref="Verified"/> = true is loaded, the capture only records raw bytes.
/// </summary>
public sealed record CimDefinitions
{
    /// <summary>Where the numbers came from: header file name and version, or the vendor document. Required; a definitions file without a source is rejected.</summary>
    public string? Source { get; init; }

    /// <summary>The operator attests that the numbers and the layout were copied from <see cref="Source"/> and checked. Decoding is skipped when false.</summary>
    public bool Verified { get; init; }

    /// <summary>WFS_INF_CIM_CASH_UNIT_INFO as defined by the header. Null means "not supplied": no query is sent.</summary>
    public uint? CashUnitInfoCategory { get; init; }

    public LayoutSet? Layout { get; init; }

    public CanonicalMap? Canonical { get; init; }

    /// <summary>Raw status code (as text) to a label, copied from the header's WFS_CIM_STATCU* values. Unmapped codes are reported as raw.</summary>
    public IReadOnlyDictionary<string, string> StatusLabels { get; init; } = new Dictionary<string, string>();

    /// <summary>Optional: structure name to its size in bytes on x86 (4-byte pointers, pack 1). When present, a layout whose computed size differs is rejected.</summary>
    public IReadOnlyDictionary<string, int>? ExpectedSizesX86 { get; init; }

    /// <summary>Raw fwType value (as text) to a label copied from the header's WFS_CIM_TYPE* values. Unmapped values are reported as raw.</summary>
    public IReadOnlyDictionary<string, string> TypeLabels { get; init; } = new Dictionary<string, string>();

    /// <summary>WFSCIMCASHIN.usCDMType value (as text) to a label from the CDM specification (CWA 16926-5, WFS_CDM_TYPE*). Unmapped values are reported as raw.</summary>
    public IReadOnlyDictionary<string, string> CdmTypeLabels { get; init; } = new Dictionary<string, string>();

    /// <summary>Optional sanity rules checked while walking the layout (for example fwType between 1 and 6). They never change what is decoded; they report how well real bytes fit the layout.</summary>
    public IReadOnlyList<PlausibilityRule>? Plausibility { get; init; }

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, Converters = { new JsonStringEnumConverter() } };

    public static CimDefinitions Parse(string json)
    {
        var d = JsonSerializer.Deserialize<CimDefinitions>(json, Options) ?? throw new InvalidDataException("The definitions file is empty.");
        var problems = d.Validate();
        return problems.Count == 0 ? d : throw new InvalidDataException("Invalid CIM definitions: " + string.Join(" ", problems));
    }

    public static CimDefinitions Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Structural checks only. They cannot tell whether a number is the right one: that is what <see cref="Source"/> and the operator's attestation are for.</summary>
    public IReadOnlyList<string> Validate()
    {
        var p = new List<string>();
        if (string.IsNullOrWhiteSpace(Source))
        {
            p.Add("'source' is required (the header or document the numbers were copied from).");
        }

        if (CashUnitInfoCategory is { } c && (c < 100 || c > 99999))
        {
            p.Add($"cashUnitInfoCategory {c} is outside the plausible range.");
        }

        if (Verified && (CashUnitInfoCategory is null || Layout is null || Canonical is null))
        {
            p.Add("'verified' is true but the category, the layout or the canonical map is missing.");
        }

        if (Layout is not null)
        {
            p.AddRange(Layout.Validate());
            foreach (var r in Plausibility ?? [])
            {
                var f = Layout.Structs.TryGetValue(r.Struct, out var fs) ? fs.FirstOrDefault(x => x.Name == r.Field) : null;
                if (f is null || f.Type is not ("u16" or "u32" or "i32" or "chars"))
                {
                    p.Add($"plausibility rule {r.Struct}.{r.Field} does not name a scalar or chars field of the layout.");
                }
                else if (r.Printable && f.Type != "chars")
                {
                    p.Add($"plausibility rule {r.Struct}.{r.Field}: 'printable' needs a chars field.");
                }
            }

            foreach (var (name, expected) in ExpectedSizesX86 ?? new Dictionary<string, int>())
            {
                if (!Layout.Structs.ContainsKey(name))
                {
                    p.Add($"expectedSizesX86 names '{name}', which is not a defined structure.");
                }
                else if (Layout.SizeOf(name, 4) != expected)
                {
                    p.Add($"{name} computes to {Layout.SizeOf(name, 4)} bytes on x86 but the definitions expect {expected}.");
                }
            }

            foreach (var n in Canonical?.NullRules ?? [])
            {
                if (n.Target is not ("denomination" or "noteCount" or "threshold" or "rejectCount" or "retractCount" or "capacity") || string.IsNullOrWhiteSpace(n.Source) || n.WhenValues.Count == 0)
                {
                    p.Add($"nullRule for '{n.Target}' needs a known target, at least one value and a source.");
                }
            }

            if (Canonical is not null && !Layout.HasPath(Layout.Root, Canonical.UnitsField))
            {
                p.Add($"canonical.unitsField '{Canonical.UnitsField}' is not a field of the root structure '{Layout.Root}'.");
            }
        }

        return p;
    }
}

/// <summary>Pack-1 sequential structure layout, exactly how the existing translators read CEN/XFS structures. Field types are the closed set below.</summary>
public sealed record LayoutSet
{
    public string Root { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, IReadOnlyList<FieldDef>> Structs { get; init; } = new Dictionary<string, IReadOnlyList<FieldDef>>();

    public static readonly IReadOnlySet<string> FieldTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "u16", "u32", "i32", "chars", "ptrString", "ptrMultiString", "ptrStruct", "ptrStructPtrArray", "ptrU16Array", "ptrOpaque", "ptrU16ZeroTerm",
    };

    /// <summary>Pack-1 size of a structure with the given pointer width (4 = x86). Pointer-typed fields are one pointer each; chars are their length.</summary>
    public int SizeOf(string structName, int pointerSize) => Structs[structName].Sum(f => f.Type switch
    {
        "u16" => 2,
        "u32" or "i32" => 4,
        "chars" => f.Length ?? 0,
        _ => pointerSize,
    });

    public bool HasPath(string structName, string field) => Structs.TryGetValue(structName, out var f) && f.Any(x => x.Name == field);

    public IReadOnlyList<string> Validate()
    {
        var p = new List<string>();
        if (!Structs.ContainsKey(Root))
        {
            p.Add($"layout.root '{Root}' is not a defined structure.");
        }

        foreach (var (name, fields) in Structs)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in fields)
            {
                if (!seen.Add(f.Name))
                {
                    p.Add($"{name}.{f.Name} is defined twice.");
                }

                if (!FieldTypes.Contains(f.Type))
                {
                    p.Add($"{name}.{f.Name}: unknown type '{f.Type}'.");
                }

                if (f.Type == "chars" && f.Length is not (> 0 and <= 64))
                {
                    p.Add($"{name}.{f.Name}: 'chars' needs a length from 1 to 64.");
                }

                if (f.Type is "ptrStruct" or "ptrStructPtrArray" && (f.Struct is null || !Structs.ContainsKey(f.Struct)))
                {
                    p.Add($"{name}.{f.Name}: structure '{f.Struct}' is not defined.");
                }

                if (f.Type is "ptrStructPtrArray" or "ptrU16Array" && (f.Count is null || !fields.Any(x => x.Name == f.Count && x.Type is "u16" or "u32")))
                {
                    p.Add($"{name}.{f.Name}: 'count' must name an earlier or later u16/u32 field of the same structure.");
                }
            }
        }

        return p;
    }
}

/// <summary>Target is a canonical name: denomination, noteCount, threshold, rejectCount, retractCount or capacity. WhenField is a unit field; the target is null when that field holds one of WhenValues.</summary>
public sealed record NullRule(string Target, string WhenField, IReadOnlyList<long> WhenValues, string Source);

public sealed record PlausibilityRule(string Struct, string Field, long? Min = null, long? Max = null, bool Printable = false, string? Source = null)
{
    /// <summary>True when a numeric value is inside Min..Max, or when every byte before the first NUL of a chars value is printable ASCII (when Printable).</summary>
    public bool Accepts(long? number, byte[]? chars) =>
        chars is not null ? !Printable || chars.TakeWhile(b => b != 0).All(b => b is >= 32 and < 127) : number is { } n && (Min is null || n >= Min) && (Max is null || n <= Max);
}

public sealed record FieldDef(string Name, string Type, int? Length = null, string? Struct = null, string? Count = null);

/// <summary>Which decoded field means what. Every name is a field name from the layout; a name that is absent or unmapped leaves the value null.</summary>
public sealed record CanonicalMap
{
    /// <summary>Root field holding the array of cash units (a ptrStructPtrArray).</summary>
    public string UnitsField { get; init; } = string.Empty;

    public string? LogicalId { get; init; }

    public string? PhysicalId { get; init; }

    public string? Currency { get; init; }

    public string? Denomination { get; init; }

    public string? NoteCount { get; init; }

    public string? Status { get; init; }

    public string? Capacity { get; init; }

    public string? Threshold { get; init; }

    public string? RejectCount { get; init; }

    public string? RetractCount { get; init; }

    /// <summary>Spec-based rules that make a canonical value null instead of a misleading number (for example a count that is not an item count). The raw value is always kept in the decoded tree and in the inventory.</summary>
    public IReadOnlyList<NullRule>? NullRules { get; init; }

    /// <summary>Unit field holding the array of physical units (a ptrStructPtrArray), when the structure has one.</summary>
    public string? PhysicalUnitsField { get; init; }

    public string? PhysicalPhysicalId { get; init; }

    public string? PhysicalNoteCount { get; init; }

    public string? PhysicalCapacity { get; init; }

    public string? PhysicalStatus { get; init; }
}
