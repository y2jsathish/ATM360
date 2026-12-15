using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

/// <summary>
/// CIM cash-unit capture tests. THE LAYOUT AND CATEGORY BELOW ARE SYNTHETIC, invented for these tests. They prove the definitions loader, the bounded
/// decoder, the raw capture, the comparison and the safety rules. They say nothing about what a DN200V returns.
/// </summary>
public class CimCashUnitTests
{
    private const uint SyntheticCategory = 99001;

    private const string SyntheticDefinitions = """
    {
      "source": "SYNTHETIC test layout - not a CEN/XFS definition",
      "verified": true,
      "cashUnitInfoCategory": 99001,
      "layout": {
        "root": "Root",
        "structs": {
          "Root": [ { "name": "Count", "type": "u16" }, { "name": "Items", "type": "ptrStructPtrArray", "struct": "Item", "count": "Count" } ],
          "Item": [
            { "name": "Id", "type": "u16" }, { "name": "Code", "type": "chars", "length": 5 }, { "name": "Cur", "type": "chars", "length": 3 },
            { "name": "Face", "type": "u32" }, { "name": "Qty", "type": "u32" }, { "name": "State", "type": "u16" }, { "name": "Cap", "type": "u32" },
            { "name": "NumParts", "type": "u16" }, { "name": "Parts", "type": "ptrStructPtrArray", "struct": "Part", "count": "NumParts" },
            { "name": "Label", "type": "ptrString" }
          ],
          "Part": [ { "name": "PCode", "type": "chars", "length": 5 }, { "name": "PQty", "type": "u32" }, { "name": "PCap", "type": "u32" }, { "name": "PState", "type": "u16" } ]
        }
      },
      "canonical": { "unitsField": "Items", "logicalId": "Id", "physicalId": "Code", "currency": "Cur", "denomination": "Face", "noteCount": "Qty", "status": "State", "capacity": "Cap",
                     "physicalUnitsField": "Parts", "physicalPhysicalId": "PCode", "physicalNoteCount": "PQty", "physicalCapacity": "PCap", "physicalStatus": "PState" },
      "statusLabels": { "0": "Ok", "4": "Empty" }
    }
    """;

    private static nint Item(NativeGraph g, int id, string code, string cur, long face, long qty, int state, long cap, nint parts, int numParts, nint label = 0) =>
        g.Alloc(new Packed().U16(id).Chars(code, 5).Chars(cur, 3).U32(face).U32(qty).U16(state).U32(cap).U16(numParts).Ptr(parts).Ptr(label).ToArray());

    private static nint Table(NativeGraph g, params nint[] items) => g.Alloc(items.Aggregate(new Packed(), (p, i) => p.Ptr(i)).ToArray());

    // ---------------------------------------------------------------- definitions

    [Fact]
    public void A_definitions_file_needs_a_source()
    {
        Assert.Throws<InvalidDataException>(() => CimDefinitions.Parse("""{ "cashUnitInfoCategory": 99001 }"""));
    }

    [Fact]
    public void A_verified_file_must_carry_the_category_the_layout_and_the_map()
    {
        Assert.Throws<InvalidDataException>(() => CimDefinitions.Parse("""{ "source": "x", "verified": true }"""));
    }

    [Theory]
    [InlineData("""{ "source":"x","layout":{"root":"R","structs":{"R":[{"name":"A","type":"float"}]}} }""")]
    [InlineData("""{ "source":"x","layout":{"root":"R","structs":{"R":[{"name":"A","type":"chars"}]}} }""")]
    [InlineData("""{ "source":"x","layout":{"root":"R","structs":{"R":[{"name":"P","type":"ptrStruct","struct":"Missing"}]}} }""")]
    [InlineData("""{ "source":"x","layout":{"root":"R","structs":{"R":[{"name":"P","type":"ptrU16Array","count":"Nope"}]}} }""")]
    [InlineData("""{ "source":"x","layout":{"root":"Absent","structs":{"R":[]}} }""")]
    public void A_malformed_layout_is_rejected_before_any_query(string json) => Assert.Throws<InvalidDataException>(() => CimDefinitions.Parse(json));

    [Fact]
    public void The_shipped_template_carries_no_category_and_cannot_be_used_until_a_source_is_filled_in()
    {
        var path = Path.Combine(SafetyTests.FindRepoRoot(), "tools", "XfsExplorer", "docs", "cim-definitions.template.json");
        var text = File.ReadAllText(path);
        Assert.Contains("\"verified\": false", text, StringComparison.Ordinal);
        Assert.Contains("\"cashUnitInfoCategory\": null", text, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => CimDefinitions.Load(path)); // no source, so it cannot be mistaken for a real definition
    }

    // ---------------------------------------------------------------- decoder (CIM-CASH-002..006, synthetic)

    private static (NativeGraph G, nint Root) TwoUnits()
    {
        var g = new NativeGraph();
        var part1 = g.Alloc(new Packed().Chars("PU-A", 5).U32(60).U32(100).U16(0).ToArray());
        var part2 = g.Alloc(new Packed().Chars("PU-B", 5).U32(40).U32(100).U16(0).ToArray());
        var parts = Table(g, part1, part2);
        var label = g.Alloc("Synthetic\0"u8.ToArray());
        var u1 = Item(g, 1, "CU-01", "AED", 100, 100, 0, 200, parts, 2, label);
        var u2 = Item(g, 2, "CU-02", "AED", 500, 0, 4, 200, 0, 0);
        var root = g.Alloc(new Packed().U16(2).Ptr(Table(g, u1, u2)).ToArray());
        return (g, root);
    }

    [Fact] // CIM-CASH-002 / 003
    public void Several_units_with_nested_physical_units_decode_into_the_canonical_view()
    {
        var (g, root) = TwoUnits();
        using var _ = g;
        var defs = CimDefinitions.Parse(SyntheticDefinitions);
        var outcome = new NativeLayoutDecoder(g).Decode(root, defs.Layout!);
        Assert.False(outcome.HasErrors);
        var units = CimCashUnitCapture.MapUnits(outcome.Root!, defs);

        Assert.Equal(2, units.Count);
        Assert.Equal(1, units[0].LogicalId);
        Assert.Equal("CU-01", units[0].PhysicalId);
        Assert.Equal("AED", units[0].Currency);
        Assert.Equal(100, units[0].Denomination);
        Assert.Equal(100, units[0].NoteCount);
        Assert.Equal("Ok", units[0].Status);
        Assert.Equal(2, units[0].PhysicalUnits.Count);
        Assert.Equal(60, units[0].PhysicalUnits[0].NoteCount);
        Assert.Equal("Empty", units[1].Status);
        Assert.Equal(0, units[1].NoteCount);          // reported zero is zero ...
        Assert.Empty(units[1].PhysicalUnits);         // ... and a null pointer table is "none reported"
        Assert.Contains(outcome.Diagnostics, d => d.Severity == "Info" && d.Message.StartsWith("Null pointer", StringComparison.Ordinal));
    }

    [Fact] // CIM-CASH-004: a field the map does not name stays null, never zero
    public void An_unmapped_field_is_null_not_zero()
    {
        var (g, root) = TwoUnits();
        using var _ = g;
        var defs = CimDefinitions.Parse(SyntheticDefinitions) with { Canonical = CimDefinitions.Parse(SyntheticDefinitions).Canonical! with { Denomination = null, Threshold = null } };
        var units = CimCashUnitCapture.MapUnits(new NativeLayoutDecoder(g).Decode(root, defs.Layout!).Root!, defs);
        Assert.All(units, u => { Assert.Null(u.Denomination); Assert.Null(u.Threshold); Assert.Null(u.RejectCount); Assert.Null(u.RetractCount); });
    }

    [Fact] // CIM-CASH-005
    public void A_null_root_and_an_empty_list_are_handled()
    {
        var defs = CimDefinitions.Parse(SyntheticDefinitions);
        using var g = new NativeGraph();
        Assert.True(new NativeLayoutDecoder(g).Decode(0, defs.Layout!).HasErrors);

        var emptyRoot = g.Alloc(new Packed().U16(0).Ptr(0).ToArray());
        var outcome = new NativeLayoutDecoder(g).Decode(emptyRoot, defs.Layout!);
        Assert.False(outcome.HasErrors);
        Assert.Empty(CimCashUnitCapture.MapUnits(outcome.Root!, defs));
    }

    [Fact] // CIM-CASH-006
    public void A_count_above_the_limit_an_unreadable_pointer_and_a_missing_terminator_stop_that_branch_with_a_diagnostic()
    {
        var defs = CimDefinitions.Parse(SyntheticDefinitions);
        using var g = new NativeGraph();

        var tooMany = g.Alloc(new Packed().U16(5000).Ptr(g.Alloc(new byte[16])).ToArray());
        var a = new NativeLayoutDecoder(g).Decode(tooMany, defs.Layout!);
        Assert.Contains(a.Diagnostics, d => d.Severity == "Error" && d.Message.Contains("outside 0..", StringComparison.Ordinal));
        Assert.Null(a.Root!["Items"]);

        var wild = g.Alloc(new Packed().U16(1).Ptr(unchecked((nint)0x7FFF0000)).ToArray()); // not a block we own: unreadable
        var b = new NativeLayoutDecoder(g).Decode(wild, defs.Layout!);
        Assert.Contains(b.Diagnostics, d => d.Severity == "Error" && d.Message.Contains("not readable", StringComparison.Ordinal));

        var unterminated = g.Alloc([.. Enumerable.Repeat((byte)'A', 300)]);
        var item = Item(g, 1, "CU", "AED", 1, 1, 0, 1, 0, 0, unterminated);
        var c = new NativeLayoutDecoder(g).Decode(g.Alloc(new Packed().U16(1).Ptr(Table(g, item)).ToArray()), defs.Layout!);
        Assert.Contains(c.Diagnostics, d => d.Message.Contains("No terminator", StringComparison.Ordinal));

        var truncatedStruct = g.Alloc([1, 0, 2]); // far smaller than the Root structure
        Assert.True(new NativeLayoutDecoder(g).Decode(truncatedStruct, defs.Layout!).HasErrors);
    }

    // ---------------------------------------------------------------- raw graph capture

    [Fact]
    public void The_raw_graph_follows_only_readable_pointers_within_the_budget()
    {
        var (g, root) = TwoUnits();
        using var _ = g;
        var graph = DeepRawCaptureEngine.Capture(root, g);
        Assert.True(graph.Regions.Count >= 4);
        Assert.Equal((ulong)root, graph.Regions[0].Address);
        Assert.All(graph.Regions.Skip(1), r => Assert.NotNull(r.ReferencedFrom));

        var capped = DeepRawCaptureEngine.Capture(root, g, new DeepCaptureOptions(MaxRegions: 2));
        Assert.Equal(2, capped.Regions.Count);
        Assert.Contains(capped.Notes, n => n.StartsWith("Budget reached", StringComparison.Ordinal));
        Assert.Empty(DeepRawCaptureEngine.Capture(0, g).Regions);
        Assert.Empty(DeepRawCaptureEngine.Capture(root, new NullMemoryProbe()).Regions);
    }

    // ---------------------------------------------------------------- capture orchestration through the read-only native seam

    private static async Task<(CimCashUnitCaptureResult Result, FakeXfsNative Fake)> Run(CimDefinitions? defs, byte[]? payload, int? error = null)
    {
        var fake = new FakeXfsNative();
        if (payload is not null)
        {
            fake.Payloads[SyntheticCategory] = payload;
        }

        if (error is { } e)
        {
            fake.GetInfoErrors[SyntheticCategory] = e;
        }

        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("CIM30", DeviceClassId.Cim);
        using var probe = new NativeGraph(adoptFirstUnknownAddressWithLength: payload?.Length ?? 64);
        var result = await CimCashUnitCapture.CaptureAsync(session, "CIM30", defs, probe);
        Assert.Equal(0, fake.ExecuteCalls);    // read-only: never an execute
        Assert.Equal(0, fake.Outstanding);     // the WFSRESULT was freed exactly once
        return (result, fake);
    }

    [Fact]
    public async Task Without_definitions_no_query_is_sent()
    {
        var (r, fake) = await Run(null, null);
        Assert.Equal(CimCaptureStatus.NotConfigured, r.Status);
        Assert.Equal(0, fake.Count("GetInfo"));
    }

    [Fact]
    public async Task Unverified_definitions_query_and_keep_raw_evidence_but_decode_nothing()
    {
        var defs = CimDefinitions.Parse(SyntheticDefinitions) with { Verified = false };
        var payload = new Packed().U16(0).Ptr(0).ToArray();
        var (r, fake) = await Run(defs, payload);
        Assert.Equal(CimCaptureStatus.RawOnly, r.Status);
        Assert.Equal(1, fake.Count("GetInfo"));
        Assert.Empty(r.Units);
        Assert.NotNull(r.Raw);
        Assert.NotEmpty(r.RawGraph!.Regions);
    }

    [Fact]
    public async Task A_verified_synthetic_definition_decodes_through_the_session()
    {
        var defs = CimDefinitions.Parse(SyntheticDefinitions);
        using var g = new NativeGraph();
        var item = Item(g, 7, "CU-07", "AED", 200, 33, 0, 100, 0, 0);
        var payload = new Packed().U16(1).Ptr(Table(g, item)).ToArray();

        var fake = new FakeXfsNative();
        fake.Payloads[SyntheticCategory] = payload;
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("CIM30", DeviceClassId.Cim);
        using var probe = new NativeGraph(adoptFirstUnknownAddressWithLength: payload.Length);
        // the probe must also know the graph blocks
        var combined = new Union(g, probe);
        var r = await CimCashUnitCapture.CaptureAsync(session, "CIM30", defs, combined);

        Assert.Equal(CimCaptureStatus.Decoded, r.Status);
        var unit = Assert.Single(r.Units);
        Assert.Equal(7, unit.LogicalId);
        Assert.Equal(33, unit.NoteCount);
        Assert.Equal(0, fake.ExecuteCalls);
        Assert.Equal(0, fake.Outstanding);
        Assert.Contains("\"noteCount\"", CimCashUnitExport.ToJson(r), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Union(IMemoryProbe a, IMemoryProbe b) : IMemoryProbe
    {
        public int ReadableBytes(nint address, int max)
        {
            var x = a.ReadableBytes(address, max);
            return x > 0 ? x : b.ReadableBytes(address, max);
        }
    }

    [Fact]
    public async Task An_unsupported_category_is_reported_with_the_cause_and_no_retry()
    {
        var defs = CimDefinitions.Parse(SyntheticDefinitions);
        var (r, fake) = await Run(defs, null, error: (int)XfsResultCode.InvalidCategory);
        Assert.Equal(CimCaptureStatus.QueryFailed, r.Status);
        Assert.Equal((int)XfsResultCode.InvalidCategory, r.ResultCode);
        Assert.Contains(r.Diagnostics, d => d.Message.Contains("does not support this category", StringComparison.Ordinal));
        Assert.Equal(1, fake.Count("GetInfo"));
    }

    // ---------------------------------------------------------------- comparison and export

    [Fact]
    public void Comparison_reports_match_mismatch_missing_and_not_compared()
    {
        var (g, root) = TwoUnits();
        using var _ = g;
        var defs = CimDefinitions.Parse(SyntheticDefinitions);
        var units = CimCashUnitCapture.MapUnits(new NativeLayoutDecoder(g).Decode(root, defs.Layout!).Root!, defs);
        var native = DnNativeComparison.ParseNative("""[ {"logicalId":1,"currency":"AED","denomination":100,"noteCount":99}, {"logicalId":9,"noteCount":1} ]""");

        var rows = DnNativeComparison.Compare(units, native);

        Assert.Contains(rows, r => r.Unit == "#1" && r.Field == "currency" && r.Result == "Match");
        Assert.Contains(rows, r => r.Unit == "#1" && r.Field == "noteCount" && r.Result == "Mismatch");
        Assert.Contains(rows, r => r.Unit == "#1" && r.Field == "status" && r.Result == "NotCompared");
        Assert.Contains(rows, r => r.Unit == "#9" && r.Result == "Missing in Explorer");
        Assert.Contains(rows, r => r.Unit == "#2" && r.Result == "Not in native input");
    }

    [Fact]
    public async Task The_report_says_when_nothing_was_queried_or_compared()
    {
        var (r, _) = await Run(null, null);
        var md = CimCashUnitExport.ToMarkdown(r);
        Assert.Contains("NotConfigured", md, StringComparison.Ordinal);
        Assert.Contains("Not performed: no DN native values", md, StringComparison.Ordinal);
        Assert.Contains("WFSGetInfo only", md, StringComparison.Ordinal);
    }
}
