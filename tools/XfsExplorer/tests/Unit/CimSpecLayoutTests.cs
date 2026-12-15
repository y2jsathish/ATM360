using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

/// <summary>
/// Layout validation of the shipped definitions against CWA 16926-15:2022 (XFS 3.50), section 12 "C - Header file", xfscim.h, pack 1.
/// The byte buffers below are BUILT FROM THAT HEADER by the tests. They are not DN200V output and prove nothing about what the DN returns.
/// </summary>
public class CimSpecLayoutTests
{
    private static string DefinitionsPath => Path.Combine(SafetyTests.FindRepoRoot(), "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json");

    private static CimDefinitions Defs => CimDefinitions.Load(DefinitionsPath);

    [Fact]
    public void The_category_is_CIM_SERVICE_OFFSET_plus_3_which_is_1303()
    {
        // WFS_SERVICE_CLASS_CIM (13) * 100 + WFS_INF_CIM_CASH_UNIT_INFO offset 3 (spec header, section 12)
        Assert.Equal(13u * 100 + 3, Defs.CashUnitInfoCategory);
        Assert.True(Defs.Verified);
        Assert.Contains("CWA 16926-15:2022", Defs.Source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WFSCIMCASHINFO", 6)]
    [InlineData("WFSCIMCASHIN", 88)]
    [InlineData("WFSCIMPHCU", 51)]
    [InlineData("WFSCIMNOTENUMBERLIST", 6)]
    [InlineData("WFSCIMNOTENUMBER", 6)]
    public void Structure_sizes_on_x86_pack_1_match_the_header(string name, int size) => Assert.Equal(size, Defs.Layout!.SizeOf(name, 4));

    [Fact]
    public void Field_offsets_match_a_hand_derivation_of_the_header()
    {
        var expected = new[]
        {
            ("usNumber", 0), ("fwType", 2), ("fwItemType", 6), ("cUnitID", 10), ("cCurrencyID", 15), ("ulValues", 18), ("ulCashInCount", 22), ("ulCount", 26),
            ("ulMaximum", 30), ("usStatus", 34), ("bAppLock", 36), ("lpNoteNumberList", 40), ("usNumPhysicalCUs", 44), ("lppPhysical", 46), ("lpszExtra", 50),
            ("lpusNoteIDs", 54), ("usCDMType", 58), ("lpszCashUnitName", 60), ("ulInitialCount", 64), ("ulDispensedCount", 68), ("ulPresentedCount", 72),
            ("ulRetractedCount", 76), ("ulRejectCount", 80), ("ulMinimum", 84),
        };
        var offset = 0;
        var fields = Defs.Layout!.Structs["WFSCIMCASHIN"];
        Assert.Equal(expected.Length, fields.Count);
        for (var i = 0; i < fields.Count; i++)
        {
            Assert.Equal(expected[i].Item1, fields[i].Name);
            Assert.Equal(expected[i].Item2, offset);
            offset += fields[i].Type switch { "u16" => 2, "u32" or "i32" => 4, "chars" => fields[i].Length!.Value, _ => 4 };
        }

        Assert.Equal(88, offset);
    }

    [Fact]
    public void A_definitions_file_with_a_wrong_expected_size_is_rejected()
    {
        var text = File.ReadAllText(DefinitionsPath).Replace("\"WFSCIMCASHIN\": 88", "\"WFSCIMCASHIN\": 84", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => CimDefinitions.Parse(text));
    }

    // ---- a buffer assembled exactly as the 3.50 header lays it out

    private static (NativeGraph G, nint Root) Build()
    {
        var g = new NativeGraph();
        nint Str(string s) => g.Alloc([.. System.Text.Encoding.ASCII.GetBytes(s), 0]);
        nint Table(params nint[] p) => g.Alloc(p.Aggregate(new Packed(), (b, x) => b.Ptr(x)).ToArray());

        nint Phcu(string id, long cashIn, long count, long max, int status) =>
            g.Alloc(new Packed().Ptr(Str("POS-" + id)).Chars(id, 5).U32(cashIn).U32(count).U32(max).U16(status).U32(1).Ptr(0).U32(0).U32(0).U32(0).U32(0).U32(0).ToArray());

        var nn1 = g.Alloc(new Packed().U16(263).U32(40).ToArray());
        var nn2 = g.Alloc(new Packed().U16(265).U32(10).ToArray());
        var noteList = g.Alloc(new Packed().U16(2).Ptr(Table(nn1, nn2)).ToArray());
        var noteIds = g.Alloc(new Packed().U16(263).U16(265).U16(0).ToArray());
        var extra = g.Alloc([.. "K=V"u8.ToArray(), 0, .. "K2=V2"u8.ToArray(), 0, 0]);

        nint Cash(int number, int type, string id, string cur, long values, long count, long max, int status, nint list, nint[] phys, nint ids, string? name, long rejects, long retracts) =>
            g.Alloc(new Packed().U16(number).U32(type).U32(0x20).Chars(id, 5).Chars(cur, 3).U32(values).U32(count + rejects).U32(count).U32(max).U16(status).U32(0)
                .Ptr(list).U16(phys.Length).Ptr(phys.Length == 0 ? 0 : Table(phys)).Ptr(extra).Ptr(ids).U16(0).Ptr(name is null ? 0 : Str(name))
                .U32(count).U32(0).U32(0).U32(retracts).U32(rejects).U32(0).ToArray());

        var u1 = Cash(1, 1, "CU001", "AED", 0, 50, 900, 0, noteList, [Phcu("PU001", 50, 50, 1000, 0)], noteIds, "Mixed", 3, 0);
        var u2 = Cash(2, 5, "CU002", "   ", 0, 7, 0, 2, 0, [], 0, null, 0, 7);
        var info = g.Alloc(new Packed().U16(2).Ptr(Table(u1, u2)).ToArray());
        return (g, info);
    }

    [Fact]
    public void A_spec_shaped_buffer_decodes_with_every_field_in_the_right_place()
    {
        var (g, root) = Build();
        using var _ = g;
        var d = Defs;
        var outcome = new NativeLayoutDecoder(g).Decode(root, d.Layout!);
        Assert.False(outcome.HasErrors);

        var units = CimCashUnitCapture.MapUnits(outcome.Root!, d);
        Assert.Equal(2, units.Count);
        var u = units[0];
        Assert.Equal(1, u.LogicalId);
        Assert.Equal("CU001", u.PhysicalId);
        Assert.Equal("AED", u.Currency);
        Assert.Equal(50, u.NoteCount);
        Assert.Equal(900, u.Threshold);
        Assert.Equal(3, u.RejectCount);
        Assert.Equal("STATCUOK", u.Status);
        Assert.Null(u.Capacity); // the spec has no logical capacity field
        var p = Assert.Single(u.PhysicalUnits);
        Assert.Equal("PU001", p.PhysicalId);
        Assert.Equal(1000, p.Capacity);
        Assert.Equal(50, p.NoteCount);

        Assert.Equal("STATCUHIGH", units[1].Status);
        Assert.Equal(7, units[1].RetractCount);
        Assert.Empty(units[1].PhysicalUnits);

        // the nested lists are in the raw decode too
        var cash = (Dictionary<string, object?>)((List<object?>)outcome.Root!["lppCashIn"]!)[0]!;
        Assert.Equal(new List<object?> { 263L, 265L }, (List<object?>)cash["lpusNoteIDs"]!);
        var notes = (Dictionary<string, object?>)cash["lpNoteNumberList"]!;
        Assert.Equal(2, ((List<object?>)notes["lppNoteNumber"]!).Count);
        Assert.Equal("Mixed", cash["lpszCashUnitName"]);
    }

    [Fact]
    public void A_shorter_older_layout_cannot_be_decoded_as_3_50_without_the_probe_stopping_it()
    {
        // a buffer sized for only the first part of WFSCIMCASHIN: the fields past it are unreadable, so the decoder must stop with a diagnostic, never read on
        using var g = new NativeGraph();
        var shortCash = g.Alloc(new byte[58]); // ends before usCDMType (offset 58)
        var info = g.Alloc(new Packed().U16(1).Ptr(g.Alloc(new Packed().Ptr(shortCash).ToArray())).ToArray());
        var outcome = new NativeLayoutDecoder(g).Decode(info, Defs.Layout!);
        Assert.True(outcome.HasErrors);
        Assert.Contains(outcome.Diagnostics, x => x.Message.Contains("not readable", StringComparison.Ordinal) || x.Message.Contains("smaller", StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_zero_terminator_in_the_note_id_list_is_reported()
    {
        using var g = new NativeGraph();
        // lpusNoteIDs points at 4 readable bytes with no zero entry
        var ids = g.Alloc(new Packed().U16(1).U16(2).ToArray());
        var cash = g.Alloc(new Packed().U16(1).U32(2).U32(0).Chars("C", 5).Chars("AED", 3).U32(0).U32(0).U32(0).U32(0).U16(0).U32(0).Ptr(0).U16(0).Ptr(0).Ptr(0).Ptr(ids)
            .U16(0).Ptr(0).U32(0).U32(0).U32(0).U32(0).U32(0).U32(0).ToArray());
        var info = g.Alloc(new Packed().U16(1).Ptr(g.Alloc(new Packed().Ptr(cash).ToArray())).ToArray());
        var outcome = new NativeLayoutDecoder(g).Decode(info, Defs.Layout!);
        Assert.Contains(outcome.Diagnostics, x => x.Path.EndsWith("lpusNoteIDs", StringComparison.Ordinal) && x.Severity == "Error");
    }

    [Fact]
    public void Status_comparison_accepts_the_header_name_and_the_plain_word_but_not_a_different_status()
    {
        var (g, root) = Build();
        using var _ = g;
        var units = CimCashUnitCapture.MapUnits(new NativeLayoutDecoder(g).Decode(root, Defs.Layout!).Root!, Defs);
        var rows = DnNativeComparison.Compare(units, DnNativeComparison.ParseNative("""[ {"logicalId":1,"status":"Ok"}, {"logicalId":2,"status":"Empty"} ]"""));
        Assert.Contains(rows, r => r.Unit == "#1" && r.Field == "status" && r.Result == "Match");
        Assert.Contains(rows, r => r.Unit == "#2" && r.Field == "status" && r.Result == "Mismatch");
    }
}

/// <summary>Stage A corrections found in the first DN200V evidence: the walk must copy only exact structure sizes, never surrounding heap.</summary>
public class CimGuidedCaptureTests
{
    private static CimDefinitions Defs => CimDefinitions.Load(Path.Combine(SafetyTests.FindRepoRoot(), "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json"));

    [Fact]
    public void The_guided_walk_copies_only_exact_structure_sizes_and_not_the_heap_around_them()
    {
        using var g = new NativeGraph();
        var noiseTarget = g.Alloc(Enumerable.Repeat((byte)0xAB, 512).ToArray());
        // the result buffer sits in a 4096-byte block full of pointer-looking words, as on the DN (the real structure is 6 bytes)
        var big = new byte[4096];
        for (var i = 6; i + 4 <= big.Length; i += 1)
        {
            BitConverter.GetBytes((int)noiseTarget).CopyTo(big, i);
        }

        var table = g.Alloc(new Packed().Ptr(0).ToArray());
        new Packed().U16(0).Ptr(table).ToArray().CopyTo(big, 0);
        var root = g.Alloc(big);
        var outcome = new NativeLayoutDecoder(g).Decode(root, Defs.Layout!, Defs.Plausibility);
        Assert.NotNull(outcome.Regions);
        Assert.All(outcome.Regions!, r => Assert.True(r.Bytes <= 2 + nint.Size, $"{r.ReferencedFrom} copied {r.Bytes} bytes"));
        Assert.DoesNotContain(outcome.Regions!, r => r.Address == (ulong)noiseTarget);
    }

    [Fact]
    public void Plausibility_rules_report_how_well_bytes_fit_without_publishing_values()
    {
        using var g = new NativeGraph();
        nint Cash(int type, int status) => g.Alloc(new Packed().U16(1).U32(type).U32(0x20).Chars("CU001", 5).Chars("AED", 3).U32(0).U32(0).U32(0).U32(0).U16(status).U32(0).Ptr(0).U16(0).Ptr(0)
            .Ptr(0).Ptr(0).U16(0).Ptr(0).U32(0).U32(0).U32(0).U32(0).U32(0).U32(0).ToArray());
        var table = g.Alloc(new Packed().Ptr(Cash(2, 0)).Ptr(Cash(77, 99)).ToArray());
        var root = g.Alloc(new Packed().U16(2).Ptr(table).ToArray());
        var outcome = new NativeLayoutDecoder(g).Decode(root, Defs.Layout!, Defs.Plausibility);
        Assert.Contains(outcome.Diagnostics, d => d.Path == "plausibility:WFSCIMCASHIN.fwType" && d.Message.StartsWith("1 of 2", StringComparison.Ordinal));
        Assert.Contains(outcome.Diagnostics, d => d.Path == "plausibility:WFSCIMCASHIN.usStatus" && d.Message.StartsWith("1 of 2", StringComparison.Ordinal));
        Assert.Contains(outcome.Diagnostics, d => d.Path == "plausibility:WFSCIMCASHIN.usNumber" && d.Message.StartsWith("2 of 2", StringComparison.Ordinal));
    }

    [Fact]
    public void A_plausibility_rule_naming_a_missing_field_is_rejected()
    {
        var text = File.ReadAllText(Path.Combine(SafetyTests.FindRepoRoot(), "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json")).Replace("\"field\": \"fwType\"", "\"field\": \"nope\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => CimDefinitions.Parse(text));
    }
}
