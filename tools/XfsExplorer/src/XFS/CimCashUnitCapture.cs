using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.XFS;

public enum CimCaptureStatus
{
    /// <summary>No definitions file (or no category) was supplied. No query was sent.</summary>
    NotConfigured = 0,
    QueryFailed,
    /// <summary>The query succeeded and the raw evidence was captured, but there is no verified layout, so nothing was decoded.</summary>
    RawOnly,
    DecodeFailed,
    Decoded,
}

/// <summary>Everything optional is null: a value the service provider did not report (or the layout did not map) is never shown as zero.</summary>
public sealed record CimCashUnitView(
    long? LogicalId,
    string? PhysicalId,
    string? Currency,
    long? Denomination,
    long? NoteCount,
    string? Status,
    long? StatusRaw,
    long? Capacity,
    long? Threshold,
    long? RejectCount,
    long? RetractCount,
    IReadOnlyList<CimPhysicalUnitView> PhysicalUnits);

public sealed record CimPhysicalUnitView(string? PhysicalId, long? NoteCount, long? Capacity, string? Status, long? StatusRaw);

public sealed record CimCashUnitCaptureResult(
    DateTimeOffset CapturedUtc,
    string LogicalName,
    uint? Category,
    CimCaptureStatus Status,
    string? DefinitionsSource,
    bool DefinitionsVerified,
    int? ResultCode,
    long ElapsedMs,
    RawXfsResult? Raw,
    DeepRawCapture? RawGraph,
    IReadOnlyList<CimCashUnitView> Units,
    IReadOnlyList<DecodeDiagnostic> Diagnostics,
    IReadOnlyDictionary<string, object?>? DecodedTree);

/// <summary>
/// Read-only CIM cash-unit information capture (WFSGetInfo only). The category and the structure layout come from a lab-supplied, source-attributed
/// definitions file; nothing numeric is built in. Without a verified file the capture sends no query at all (NotConfigured). With a file whose
/// category is set but whose layout is not verified, it queries and keeps the full raw evidence (RawOnly) so the layout can be derived from real bytes.
/// </summary>
public static class CimCashUnitCapture
{
    public static async Task<CimCashUnitCaptureResult> CaptureAsync(IXfsSession session, string logicalName, CimDefinitions? definitions, IMemoryProbe probe,
        TimeSpan? timeout = null, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(probe);
        var clock = time ?? TimeProvider.System;
        var at = clock.GetUtcNow();
        if (definitions?.CashUnitInfoCategory is not { } category)
        {
            return new CimCashUnitCaptureResult(at, logicalName, null, CimCaptureStatus.NotConfigured, definitions?.Source, false, null, 0, null, null, [],
                [new DecodeDiagnostic("$", "Info", "No CIM cash-unit definitions were supplied, so no query was sent. Provide cim-definitions.json built from the DN XFSCIM.H (see the field-test procedure).")], null);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var captured = await session.GetInfoAsync(category, null, (scoped in XfsResultView v) =>
            {
                // The XFS result has no length, so memory past the real structure is unrelated heap. With a layout the walk reads exact structure sizes only;
                // the heuristic pointer scan (small budgets) is the fallback for no layout at all.
                var layout = definitions.Layout;
                var raw = RawCapture.Capture(v, probe, layout is null ? 256 : Math.Max(16, layout.SizeOf(layout.Root, nint.Size)));
                DecodeOutcome? outcome = null;
                DeepRawCapture graph;
                if (layout is not null)
                {
                    outcome = new NativeLayoutDecoder(probe).Decode(v.Buffer, layout, definitions.Plausibility);
                    graph = new DeepRawCapture(outcome.Regions ?? [], [$"Layout-guided capture: {outcome.Regions?.Count ?? 0} block(s) of exact structure size; no unrelated memory was copied."]);
                }
                else
                {
                    graph = DeepRawCaptureEngine.Capture(v.Buffer, probe);
                }

                return (raw, graph, outcome);
            }, timeout, cancellationToken).ConfigureAwait(false);

            if (captured.outcome is null || !definitions.Verified)
            {
                var why = captured.outcome is null ? "No layout was supplied." : "The definitions are not marked verified, so no value was decoded or published.";
                var diags = new List<DecodeDiagnostic> { new("$", "Info", why + " Raw evidence only.") };
                if (captured.outcome is not null)
                {
                    diags.AddRange(captured.outcome.Diagnostics.Where(x => x.Severity != "Info" || x.Path.StartsWith("plausibility:", StringComparison.Ordinal)));
                }

                return new CimCashUnitCaptureResult(at, logicalName, category, CimCaptureStatus.RawOnly, definitions.Source, definitions.Verified, captured.raw.ResultCode, sw.ElapsedMilliseconds,
                    captured.raw, captured.graph, [], diags, null);
            }

            var units = captured.outcome.Root is null ? [] : MapUnits(captured.outcome.Root, definitions);
            var status = captured.outcome.Root is null || captured.outcome.HasErrors && units.Count == 0 ? CimCaptureStatus.DecodeFailed : CimCaptureStatus.Decoded;
            return new CimCashUnitCaptureResult(at, logicalName, category, status, definitions.Source, definitions.Verified, captured.raw.ResultCode, sw.ElapsedMilliseconds,
                captured.raw, captured.graph, units, captured.outcome.Diagnostics, captured.outcome.Root);
        }
        catch (XfsException ex)
        {
            var hint = ex.ResultCode == (int)XfsResultCode.InvalidCategory || ex.ResultCode == (int)XfsResultCode.UnsupportedCategory
                ? " The service does not support this category: check cashUnitInfoCategory against the header for this service version."
                : string.Empty;
            return new CimCashUnitCaptureResult(at, logicalName, category, CimCaptureStatus.QueryFailed, definitions.Source, definitions.Verified, ex.ResultCode, sw.ElapsedMilliseconds, null, null, [],
                [new DecodeDiagnostic("$", "Error", $"{ex.Operation}: {ex.Message}{hint}")], null);
        }
        catch (TimeoutException ex)
        {
            return new CimCashUnitCaptureResult(at, logicalName, category, CimCaptureStatus.QueryFailed, definitions.Source, definitions.Verified, null, sw.ElapsedMilliseconds, null, null, [],
                [new DecodeDiagnostic("$", "Error", ex.Message)], null);
        }
    }

    public static IReadOnlyList<CimCashUnitView> MapUnits(IReadOnlyDictionary<string, object?> root, CimDefinitions defs)
    {
        var map = defs.Canonical!;
        if (!root.TryGetValue(map.UnitsField, out var list) || list is not List<object?> items)
        {
            return [];
        }

        var units = new List<CimCashUnitView>();
        foreach (var item in items.OfType<Dictionary<string, object?>>())
        {
            var phys = new List<CimPhysicalUnitView>();
            if (map.PhysicalUnitsField is { } pf && item.TryGetValue(pf, out var pl) && pl is List<object?> pitems)
            {
                foreach (var p in pitems.OfType<Dictionary<string, object?>>())
                {
                    var raw = Num(p, map.PhysicalStatus);
                    phys.Add(new CimPhysicalUnitView(Text(p, map.PhysicalPhysicalId), Num(p, map.PhysicalNoteCount), Num(p, map.PhysicalCapacity), Label(defs, raw), raw));
                }
            }

            var statusRaw = Num(item, map.Status);
            long? Canon(string target, string? field) => map.NullRules?.Any(r => r.Target == target && Num(item, r.WhenField) is { } w && r.WhenValues.Contains(w)) == true ? null : Num(item, field);
            units.Add(new CimCashUnitView(Num(item, map.LogicalId), Text(item, map.PhysicalId), Text(item, map.Currency), Canon("denomination", map.Denomination), Canon("noteCount", map.NoteCount),
                Label(defs, statusRaw), statusRaw, Canon("capacity", map.Capacity), Canon("threshold", map.Threshold), Canon("rejectCount", map.RejectCount), Canon("retractCount", map.RetractCount), phys));
        }

        return units;
    }

    private static long? Num(Dictionary<string, object?> d, string? field) => field is not null && d.TryGetValue(field, out var v) && v is long l ? l : null;

    private static string? Text(Dictionary<string, object?> d, string? field) => field is not null && d.TryGetValue(field, out var v) ? v switch
    {
        string s when s.Length > 0 => s,
        long l => l.ToString(CultureInfo.InvariantCulture),
        _ => null,
    } : null;

    private static string? Label(CimDefinitions defs, long? raw) =>
        raw is null ? null : defs.StatusLabels.TryGetValue(raw.Value.ToString(CultureInfo.InvariantCulture), out var l) ? l : $"Raw({raw})";
}

/// <summary>One value the operator read from the DN native diagnostic tool.</summary>
public sealed record DnNativeUnit(long? LogicalId, string? PhysicalId, string? Currency, long? Denomination, long? NoteCount, string? Status);

public sealed record ComparisonRow(string Unit, string Field, string? Explorer, string? Native, string Result);

public static class DnNativeComparison
{
    public static IReadOnlyList<DnNativeUnit> ParseNative(string json) =>
        JsonSerializer.Deserialize<List<DnNativeUnit>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

    /// <summary>Field-by-field comparison. A field the native input leaves null is "NotCompared", never a mismatch; a field only one side has is "Missing".</summary>
    public static IReadOnlyList<ComparisonRow> Compare(IReadOnlyList<CimCashUnitView> units, IReadOnlyList<DnNativeUnit> native)
    {
        var rows = new List<ComparisonRow>();
        foreach (var n in native)
        {
            var u = units.FirstOrDefault(x => n.LogicalId is not null ? x.LogicalId == n.LogicalId : n.PhysicalId is not null && x.PhysicalId == n.PhysicalId);
            var name = n.LogicalId is { } id ? $"#{id}" : n.PhysicalId ?? "?";
            if (u is null)
            {
                rows.Add(new ComparisonRow(name, "unit", null, "present", "Missing in Explorer"));
                continue;
            }

            if (n.PhysicalId is not null)
            {
                // the physical id is a different thing from the logical number: it must be one of this logical unit's physical units (WFSCIMPHCU.cUnitID)
                var ours = string.Join(",", u.PhysicalUnits.Select(p => p.PhysicalId).Where(x => x is not null));
                var hit = u.PhysicalUnits.Any(p => string.Equals(p.PhysicalId, n.PhysicalId, StringComparison.OrdinalIgnoreCase));
                rows.Add(new ComparisonRow(name, "physicalId", ours.Length == 0 ? null : ours, n.PhysicalId, ours.Length == 0 ? "Missing in Explorer" : hit ? "Match" : "Mismatch"));
            }

            Add(rows, name, "currency", u.Currency, n.Currency);
            Add(rows, name, "denomination", u.Denomination?.ToString(CultureInfo.InvariantCulture), n.Denomination?.ToString(CultureInfo.InvariantCulture));
            Add(rows, name, "noteCount", u.NoteCount?.ToString(CultureInfo.InvariantCulture), n.NoteCount?.ToString(CultureInfo.InvariantCulture));
            Add(rows, name, "status", u.Status, n.Status, StatusKey);
        }

        foreach (var u in units.Where(u => !native.Any(n => n.LogicalId is not null ? n.LogicalId == u.LogicalId : n.PhysicalId is not null && n.PhysicalId == u.PhysicalId)))
        {
            rows.Add(new ComparisonRow(u.LogicalId is { } id ? $"#{id}" : u.PhysicalId ?? "?", "unit", "present", null, "Not in native input"));
        }

        return rows;
    }

    /// <summary>"STATCUOK", "WFS_CIM_STATCUOK", "Ok" and "OK" are the same status; anything else is compared as written.</summary>
    private static string StatusKey(string s)
    {
        var t = s.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        var i = t.IndexOf("STATCU", StringComparison.Ordinal);
        return i >= 0 ? t[(i + 6)..] : t;
    }

    private static void Add(List<ComparisonRow> rows, string unit, string field, string? ours, string? theirs, Func<string, string>? key = null)
    {
        var k = key ?? (x => x);
        var result = theirs is null ? "NotCompared" : ours is null ? "Missing in Explorer" : string.Equals(k(ours), k(theirs), StringComparison.OrdinalIgnoreCase) ? "Match" : "Mismatch";
        rows.Add(new ComparisonRow(unit, field, ours, theirs, result));
    }
}

public static class CimCashUnitExport
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static string ToJson(CimCashUnitCaptureResult r, IReadOnlyList<ComparisonRow>? comparison = null) =>
        JsonSerializer.Serialize(new { capture = r, comparison }, Json);

    public static string ToMarkdown(CimCashUnitCaptureResult r, IReadOnlyList<ComparisonRow>? comparison = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# CIM cash-unit capture").AppendLine();
        sb.AppendLine($"- Service: `{r.LogicalName}`").AppendLine($"- Captured (UTC): {r.CapturedUtc:O}");
        sb.AppendLine($"- Category queried: {(r.Category is { } c ? c.ToString(CultureInfo.InvariantCulture) : "none (not configured)")}");
        sb.AppendLine($"- Definitions source: {r.DefinitionsSource ?? "(none)"}; verified by the operator: {r.DefinitionsVerified}");
        sb.AppendLine($"- Result: **{r.Status}**" + (r.ResultCode is { } rc ? $", XFS result code {rc}" : string.Empty)).AppendLine();
        sb.AppendLine("Read-only: WFSGetInfo only. No cash-unit counter was changed. Decoded values are only as correct as the definitions file; they are not DN-validated until the comparison below shows Match for every unit.").AppendLine();
        if (r.Units.Count > 0)
        {
            sb.AppendLine("## Units (null = not reported)").AppendLine();
            sb.AppendLine("| Logical | Physical | Currency | Denomination | Notes | Status | Capacity | Threshold | Reject | Retract |").AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var u in r.Units)
            {
                sb.AppendLine($"| {V(u.LogicalId)} | {V(u.PhysicalId)} | {V(u.Currency)} | {V(u.Denomination)} | {V(u.NoteCount)} | {V(u.Status)} | {V(u.Capacity)} | {V(u.Threshold)} | {V(u.RejectCount)} | {V(u.RetractCount)} |");
            }

            sb.AppendLine();
        }

        if (comparison is { Count: > 0 })
        {
            sb.AppendLine("## Comparison with the DN native tool").AppendLine().AppendLine("| Unit | Field | Explorer | DN native | Result |").AppendLine("|---|---|---|---|---|");
            foreach (var row in comparison)
            {
                sb.AppendLine($"| {row.Unit} | {row.Field} | {V(row.Explorer)} | {V(row.Native)} | {row.Result} |");
            }

            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("## Comparison with the DN native tool").AppendLine().AppendLine("Not performed: no DN native values were supplied.").AppendLine();
        }

        sb.AppendLine("## Diagnostics").AppendLine();
        foreach (var d in r.Diagnostics)
        {
            sb.AppendLine($"- [{d.Severity}] {d.Path}: {d.Message}");
        }

        if (r.RawGraph is { } g)
        {
            sb.AppendLine().AppendLine("## Raw evidence").AppendLine().AppendLine(string.Join(" ", g.Notes));
            sb.AppendLine($"{g.Regions.Count} region(s) are in the JSON export with their addresses; send that file for layout analysis.");
        }

        return sb.ToString();
    }

    private static string V(object? o) => o switch
    {
        null => "null",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => o.ToString() ?? "null",
    };
}
