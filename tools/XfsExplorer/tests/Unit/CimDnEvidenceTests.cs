using System.Text.Json;
using System.Text.RegularExpressions;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

/// <summary>
/// Regression tests over the REAL DN200V Stage A evidence (Explorer 1.2.1, DN_CimRm4V, category 1303), kept unmodified in tests/evidence.
/// It holds exact-size structure blocks only. Cash counts and denominations are deliberately not asserted here: they are Stage B, compared with the DN native screen.
/// </summary>
public partial class CimDnEvidenceTests
{
    private static string Root => SafetyTests.FindRepoRoot();

    private static CimDefinitions Defs => CimDefinitions.Load(Path.Combine(Root, "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json"));

    private static Dictionary<string, byte[]> Blocks()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "tools", "XfsExplorer", "tests", "evidence", "DN200V-StageA-1.2.1", "CimCashUnits.json")));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var r in doc.RootElement.GetProperty("capture").GetProperty("RawGraph").GetProperty("Regions").EnumerateArray())
        {
            var bytes = new List<byte>();
            foreach (var line in r.GetProperty("Hex").GetString()!.Split('\n'))
            {
                var m = HexLine().Match(line);
                if (m.Success)
                {
                    bytes.AddRange(Convert.FromHexString(m.Groups[1].Value.Replace(" ", string.Empty, StringComparison.Ordinal)));
                }
            }

            result[r.GetProperty("ReferencedFrom").GetString()!] = [.. bytes];
        }

        return result;
    }

    [GeneratedRegex(@"^[0-9A-F]{4}\s+((?:[0-9A-F]{2} ?)+)")]
    private static partial Regex HexLine();

    private static byte[] Unit(int i) => Blocks()[$"$.lppCashIn[{i}] (WFSCIMCASHIN, 88 bytes)"];

    [Fact]
    public void The_capture_has_the_exact_3_50_block_sizes()
    {
        var b = Blocks();
        Assert.Equal(52, b.Count);
        Assert.Equal(Defs.Layout!.SizeOf("WFSCIMCASHINFO", 4), b["$ (WFSCIMCASHINFO, 6 bytes)"].Length);
        Assert.Equal(40, b["$.lppCashIn (pointer table, 10 entries)"].Length);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(88, Unit(i).Length);
            Assert.Equal(51, b[$"$.lppCashIn[{i}].lppPhysical[0] (WFSCIMPHCU, 51 bytes)"].Length);
        }
    }

    [Fact]
    public void The_root_declares_ten_units_and_the_table_holds_ten_pointers()
    {
        var b = Blocks();
        var root = LayoutBlockReader.ReadScalars(Defs.Layout!, "WFSCIMCASHINFO", b["$ (WFSCIMCASHINFO, 6 bytes)"]);
        Assert.Equal(10L, root["usCount"]);
        Assert.NotNull(root["lppCashIn"]);
        var table = b["$.lppCashIn (pointer table, 10 entries)"];
        for (var i = 0; i < 10; i++)
        {
            Assert.NotEqual(0u, BitConverter.ToUInt32(table, i * 4));
        }
    }

    // usNumber, fwType, fwItemType, cUnitID, cCurrencyID, usStatus, usNumPhysicalCUs. Read from the bytes; structural fields only.
    public static TheoryData<int, long, long, long, string, string, long, long> Expected => new()
    {
        { 0, 1, 4, 3, "08726", "", 0, 1 },
        { 1, 2, 4, 3, "69736", "", 0, 1 },
        { 2, 3, 1, 4, "69740", "", 7, 1 },
        { 3, 4, 2, 16, "08726", "", 0, 1 },
        { 4, 5, 2, 11, "69736", "", 0, 1 },
        { 5, 6, 6, 3, "69736", "", 0, 1 },
        { 6, 7, 6, 0, "69736", "", 0, 1 },
        { 7, 8, 6, 0, "69737", "AED", 3, 1 },
        { 8, 9, 6, 0, "69738", "AED", 3, 1 },
        { 9, 10, 6, 0, "69739", "AED", 4, 1 },
    };

    [Theory]
    [MemberData(nameof(Expected))]
    public void Each_captured_unit_matches_the_3_50_field_offsets(int index, long number, long fwType, long itemType, string unitId, string currency, long status, long physical)
    {
        var v = LayoutBlockReader.ReadScalars(Defs.Layout!, "WFSCIMCASHIN", Unit(index));
        Assert.Equal(number, v["usNumber"]);
        Assert.Equal(index + 1L, v["usNumber"]);          // sequential from 1, as the spec requires
        Assert.Equal(fwType, v["fwType"]);
        Assert.Equal(itemType, v["fwItemType"]);
        Assert.Equal(unitId, v["cUnitID"]);
        Assert.Equal(currency, v["cCurrencyID"]);
        Assert.Equal(status, v["usStatus"]);
        Assert.Equal(physical, v["usNumPhysicalCUs"]);
        Assert.NotNull(v["lppPhysical"]);                  // a one-entry physical table for usNumPhysicalCUs = 1
        Assert.Equal(0L, v["bAppLock"]);                   // a BOOL that reads 0/1 at offset 36 shows the surrounding offsets are right
    }

    [Fact]
    public void The_cdm_specific_units_have_fwItemType_zero_and_a_zero_cash_in_count_as_the_spec_says()
    {
        // spec 5.3: fwItemType is zero for units that cannot accept items; ulCashInCount is zero when fwType is WFS_CIM_TYPECDMSPECIFIC (6)
        foreach (var i in new[] { 6, 7, 8, 9 })
        {
            var v = LayoutBlockReader.ReadScalars(Defs.Layout!, "WFSCIMCASHIN", Unit(i));
            Assert.Equal(6L, v["fwType"]);
            Assert.Equal(0L, v["fwItemType"]);
            Assert.Equal(0L, v["ulCashInCount"]);
        }
    }

    [Fact]
    public void The_corrected_rule_accepts_all_ten_units_and_the_old_1_to_255_rule_did_not()
    {
        var defs = Defs;
        for (var i = 0; i < 10; i++)
        {
            Assert.Empty(LayoutBlockReader.FailingRules(defs, "WFSCIMCASHIN", Unit(i)));
        }

        var old = defs with { Plausibility = [.. defs.Plausibility!.Select(r => r.Field == "fwItemType" ? r with { Min = 1 } : r)] };
        var rejected = Enumerable.Range(0, 10).Where(i => LayoutBlockReader.FailingRules(old, "WFSCIMCASHIN", Unit(i)).Contains("WFSCIMCASHIN.fwItemType")).ToArray();
        Assert.Equal(new[] { 6, 7, 8, 9 }, rejected);
    }

    [Fact]
    public void A_value_outside_the_defined_flag_mask_is_still_rejected()
    {
        var block = (byte[])Unit(0).Clone();
        block[6] = 0x00; block[7] = 0x01; // fwItemType = 0x100: not a defined flag
        Assert.Contains("WFSCIMCASHIN.fwItemType", LayoutBlockReader.FailingRules(Defs, "WFSCIMCASHIN", block));
        block = (byte[])Unit(0).Clone();
        block[2] = 9; // fwType 9 is not a defined type
        Assert.Contains("WFSCIMCASHIN.fwType", LayoutBlockReader.FailingRules(Defs, "WFSCIMCASHIN", block));
    }

    [Fact]
    public void The_physical_units_and_note_lists_in_the_capture_fit_the_layout()
    {
        var b = Blocks();
        for (var i = 0; i < 10; i++)
        {
            Assert.Empty(LayoutBlockReader.FailingRules(Defs, "WFSCIMPHCU", b[$"$.lppCashIn[{i}].lppPhysical[0] (WFSCIMPHCU, 51 bytes)"]));
        }

        var list = LayoutBlockReader.ReadScalars(Defs.Layout!, "WFSCIMNOTENUMBERLIST", b["$.lppCashIn[4].lpNoteNumberList (WFSCIMNOTENUMBERLIST, 6 bytes)"]);
        Assert.Equal(3L, list["usNumOfNoteNumbers"]);
    }

    [Fact]
    public void The_inventory_built_from_the_real_dn_evidence_lists_ten_logical_units_and_their_physical_ids_separately()
    {
        var defs = Defs;
        var b = Blocks();
        var units = new List<object?>();
        for (var i = 0; i < 10; i++)
        {
            var u = LayoutBlockReader.ReadScalars(defs.Layout!, "WFSCIMCASHIN", Unit(i)).Where(kv => !kv.Key.EndsWith("#raw", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value);
            var ph = LayoutBlockReader.ReadScalars(defs.Layout!, "WFSCIMPHCU", b[$"$.lppCashIn[{i}].lppPhysical[0] (WFSCIMPHCU, 51 bytes)"]).Where(kv => !kv.Key.EndsWith("#raw", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value);
            var name = b[$"$.lppCashIn[{i}].lppPhysical[0].lpPhysicalPositionName (string)"];
            ph["lpPhysicalPositionName"] = System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0');
            u["lppPhysical"] = new List<object?> { ph };
            units.Add(u);
        }

        var tree = new Dictionary<string, object?> { ["usCount"] = 10L, ["lppCashIn"] = units };
        var result = new CimCashUnitCaptureResult(DateTimeOffset.UnixEpoch, "DN_CimRm4V", 1303, CimCaptureStatus.Decoded, defs.Source, true, 0, 1, null, null, [], [], tree);
        var inv = CimInventoryBuilder.Build(result, defs, "t");

        Assert.Equal(Enumerable.Range(1, 10).Select(n => (long?)n).ToArray(), inv.LogicalUnits.Select(x => x.LogicalNumber).ToArray());
        Assert.Equal(10, inv.DeclaredUnitCount);
        Assert.Equal(new[] { "08726", "69736", "69740", "08726", "69736", "69736", "69736", "69737", "69738", "69739" }, inv.LogicalUnits.Select(x => x.LogicalUnitIdText).ToArray());
        Assert.All(inv.LogicalUnits, x => Assert.Single(x.PhysicalUnits));
        Assert.All(inv.LogicalUnits, x => Assert.False(string.IsNullOrEmpty(x.PhysicalUnits[0].PhysicalUnitId)));
        Assert.DoesNotContain(inv.Diagnostics, d => d.Severity == "Warning");   // repeated cUnitID text across logical units is not a logical-number duplicate
        Assert.Equal("TYPECDMSPECIFIC", inv.LogicalUnits[6].TypeLabel);
        Assert.Equal(0L, inv.LogicalUnits[6].ItemTypeRaw);
    }
}
