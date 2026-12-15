using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atm360.XfsExplorer.XFS;

/// <summary>One physical cash unit (WFSCIMPHCU) as received. Raw scalar values are kept exactly as decoded; nothing is converted or checked against the DN.</summary>
public sealed record CimInventoryPhysical(int Index, string? PhysicalUnitId, string? PositionName, long? StatusRaw, string? StatusLabel, IReadOnlyDictionary<string, object?> RawFields);

/// <summary>One logical cash unit (WFSCIMCASHIN) as received. <see cref="LogicalNumber"/> is WFSCIMCASHIN.usNumber exactly as reported: it is never assumed to be sequential or unique.</summary>
public sealed record CimInventoryUnit(
    int Index,
    long? LogicalNumber,
    string? LogicalUnitIdText,
    long? TypeRaw,
    string? TypeLabel,
    long? ItemTypeRaw,
    long? StatusRaw,
    string? StatusLabel,
    string? Currency,
    long? DeclaredPhysicalCount,
    long? CdmTypeRaw,
    string? CdmTypeLabel,
    IReadOnlyList<CimInventoryPhysical> PhysicalUnits,
    IReadOnlyDictionary<string, object?> RawFields);

public sealed record CimInventory(
    string ToolVersion,
    string Verification,
    DateTimeOffset CapturedUtc,
    string LogicalName,
    uint? Category,
    CimCaptureStatus CaptureStatus,
    string? DefinitionsSource,
    bool DefinitionsVerified,
    long? DeclaredUnitCount,
    IReadOnlyList<CimInventoryUnit> LogicalUnits,
    IReadOnlyList<DecodeDiagnostic> Diagnostics,
    IReadOnlyList<RawRegion> RawBlocks);

/// <summary>
/// Inventory-only view of a decoded WFS_INF_CIM_CASH_UNIT_INFO result: which logical units (usNumber) and which physical units exist, with the raw scalar values
/// that were received. It needs no DN native values file. Every value is labelled as not verified against the DN diagnostics.
/// </summary>
public static class CimInventoryBuilder
{
    public const string UnverifiedLabel = "UNVERIFIED against DN diagnostics: decoded from the XFS result with the CEN/XFS 3.50 layout and not compared with the DN native tool.";

    public static CimInventory Build(CimCashUnitCaptureResult r, CimDefinitions? defs, string toolVersion)
    {
        ArgumentNullException.ThrowIfNull(r);
        var diagnostics = r.Diagnostics.ToList();
        var units = new List<CimInventoryUnit>();
        long? declared = null;
        var blocks = r.RawGraph?.Regions ?? [];

        if (r.Status != CimCaptureStatus.Decoded || r.DecodedTree is null || defs?.Layout is null || defs.Canonical is null)
        {
            diagnostics.Add(new DecodeDiagnostic("$", "Warning", $"No inventory was produced: the capture status is {r.Status}. Inventory needs a verified definitions file and a decoded result; the raw blocks, if any, are included."));
            return new CimInventory(toolVersion, UnverifiedLabel, r.CapturedUtc, r.LogicalName, r.Category, r.Status, r.DefinitionsSource, r.DefinitionsVerified, null, units, diagnostics, blocks);
        }

        var map = defs.Canonical;
        var layout = defs.Layout;
        var unitStruct = layout.Structs[layout.Root].FirstOrDefault(f => f.Name == map.UnitsField)?.Struct;
        var physStruct = map.PhysicalUnitsField is { } pf && unitStruct is not null ? layout.Structs[unitStruct].FirstOrDefault(f => f.Name == pf)?.Struct : null;
        declared = layout.Structs[layout.Root].Where(f => f.Type == "u16" || f.Type == "u32").Select(f => r.DecodedTree.TryGetValue(f.Name, out var v) ? v as long? : null).FirstOrDefault(v => v is not null);

        if (r.DecodedTree.TryGetValue(map.UnitsField, out var list) && list is List<object?> items)
        {
            var index = 0;
            foreach (var item in items)
            {
                if (item is not Dictionary<string, object?> u)
                {
                    diagnostics.Add(new DecodeDiagnostic($"inventory[{index}]", "Warning", "A null unit pointer was reported; the entry is not part of the inventory."));
                    index++;
                    continue;
                }

                var physical = new List<CimInventoryPhysical>();
                if (map.PhysicalUnitsField is { } physField && u.TryGetValue(physField, out var pl) && pl is List<object?> pitems)
                {
                    var pi = 0;
                    foreach (var p in pitems.OfType<Dictionary<string, object?>>())
                    {
                        var pstatus = Num(p, map.PhysicalStatus);
                        physical.Add(new CimInventoryPhysical(pi++, Text(p, map.PhysicalPhysicalId), Text(p, "lpPhysicalPositionName"), pstatus, Label(defs.StatusLabels, pstatus), Scalars(layout, physStruct, p)));
                    }
                }

                var status = Num(u, map.Status);
                var type = Num(u, "fwType");
                var number = Num(u, map.LogicalId);
                var declaredPhysical = Num(u, "usNumPhysicalCUs");
                if (declaredPhysical is { } dp && dp != physical.Count)
                {
                    diagnostics.Add(new DecodeDiagnostic($"inventory[{index}]", "Warning", $"usNumPhysicalCUs = {dp} but {physical.Count} physical unit(s) were decoded."));
                }

                units.Add(new CimInventoryUnit(index, number, Text(u, map.PhysicalId), type, Label(defs.TypeLabels, type), Num(u, "fwItemType"), status, Label(defs.StatusLabels, status), Text(u, map.Currency),
                    declaredPhysical, Num(u, "usCDMType"), Label(defs.CdmTypeLabels, Num(u, "usCDMType")), physical, Scalars(layout, unitStruct, u)));
                index++;
            }
        }

        // usNumber is reported as received: no sequence is assumed. Only facts that can be seen in the data are noted.
        foreach (var g in units.Where(x => x.LogicalNumber is not null).GroupBy(x => x.LogicalNumber).Where(g => g.Count() > 1))
        {
            diagnostics.Add(new DecodeDiagnostic("inventory", "Warning", $"Logical number {g.Key} is reported by {g.Count()} units (indexes {string.Join(", ", g.Select(x => x.Index))})."));
        }

        foreach (var x in units.Where(x => x.LogicalNumber is null))
        {
            diagnostics.Add(new DecodeDiagnostic($"inventory[{x.Index}]", "Warning", "The unit has no logical number."));
        }

        if (declared is { } d && d != units.Count)
        {
            diagnostics.Add(new DecodeDiagnostic("inventory", "Warning", $"The root declares {d} unit(s) but {units.Count} were decoded."));
        }

        diagnostics.Add(new DecodeDiagnostic("inventory", "Info", "Logical numbers are listed as received, in array order; they are not assumed to be sequential, contiguous or unique."));
        return new CimInventory(toolVersion, UnverifiedLabel, r.CapturedUtc, r.LogicalName, r.Category, r.Status, r.DefinitionsSource, r.DefinitionsVerified, declared, units, diagnostics, blocks);
    }

    private static IReadOnlyDictionary<string, object?> Scalars(LayoutSet layout, string? structName, Dictionary<string, object?> node)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (structName is null || !layout.Structs.TryGetValue(structName, out var fields))
        {
            return result;
        }

        foreach (var f in fields.Where(f => f.Type is "u16" or "u32" or "i32" or "chars"))
        {
            result[f.Name] = node.TryGetValue(f.Name, out var v) ? v : null;
        }

        return result;
    }

    private static long? Num(Dictionary<string, object?> d, string? field) => field is not null && d.TryGetValue(field, out var v) && v is long l ? l : null;

    private static string? Text(Dictionary<string, object?> d, string? field) => field is not null && d.TryGetValue(field, out var v) ? v switch
    {
        string s when s.Length > 0 => s,
        _ => null,
    } : null;

    private static string? Label(IReadOnlyDictionary<string, string> labels, long? raw) =>
        raw is null ? null : labels.TryGetValue(raw.Value.ToString(CultureInfo.InvariantCulture), out var l) ? l : $"Raw({raw})";
}

public static class CimInventoryExport
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static string ToJson(CimInventory i) => JsonSerializer.Serialize(i, Json);

    /// <summary>The on-screen table: logical numbers and physical ids in separate columns.</summary>
    public static string ToText(CimInventory i)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CIM logical cash units on {i.LogicalName} (category {i.Category?.ToString(CultureInfo.InvariantCulture) ?? "none"}, capture {i.CaptureStatus})").AppendLine(i.Verification);
        sb.AppendLine("Logical# | Type | Status | Currency | Logical unit text | Physical unit id(s)");
        foreach (var u in i.LogicalUnits)
        {
            var phys = string.Join(", ", u.PhysicalUnits.Select(p => p.PhysicalUnitId ?? "(none)"));
            sb.AppendLine($"{u.LogicalNumber?.ToString(CultureInfo.InvariantCulture) ?? "(none)"} | {u.TypeLabel ?? "?"} | {u.StatusLabel ?? "?"} | {(string.IsNullOrWhiteSpace(u.Currency) ? "-" : u.Currency)} | {u.LogicalUnitIdText ?? "-"} | {(phys.Length == 0 ? "(none)" : phys)}");
        }

        foreach (var d in i.Diagnostics.Where(d => d.Severity != "Info"))
        {
            sb.AppendLine($"[{d.Severity}] {d.Path}: {d.Message}");
        }

        return sb.ToString();
    }
}
