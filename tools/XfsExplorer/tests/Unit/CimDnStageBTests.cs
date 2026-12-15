using System.Text.Json;
using System.Text.RegularExpressions;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

/// <summary>
/// DN200V fixtures: the four logical units the operator confirmed against the DN native diagnostics (units 5, 8, 9, 10), checked against the independent Stage A capture.
/// Units 1, 2, 3, 4, 6 and 7 are decoded and structurally consistent but NOT confirmed against the DN, and no test here certifies them.
/// </summary>
public partial class CimDnStageBTests
{
    private static string Root => SafetyTests.FindRepoRoot();

    private static CimDefinitions Defs => CimDefinitions.Load(Path.Combine(Root, "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json"));

    private static string Evidence(string name) => Path.Combine(Root, "tools", "XfsExplorer", "tests", "evidence", name);

    [GeneratedRegex(@"^[0-9A-F]{4}\s+((?:[0-9A-F]{2} ?)+)")]
    private static partial Regex HexLine();

    private static Dictionary<string, byte[]> Blocks()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Evidence("DN200V-StageA-1.2.1"), "CimCashUnits.json")));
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

    private static Dictionary<string, object?> Scalars(string structName, byte[] b) =>
        LayoutBlockReader.ReadScalars(Defs.Layout!, structName, b).Where(kv => !kv.Key.EndsWith("#raw", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value);

    /// <summary>The ten decoded units, rebuilt from the Stage A exact-size blocks exactly as the live decoder would produce them.</summary>
    private static Dictionary<string, object?> Tree()
    {
        var b = Blocks();
        var units = new List<object?>();
        for (var i = 0; i < 10; i++)
        {
            var u = Scalars("WFSCIMCASHIN", b[$"$.lppCashIn[{i}] (WFSCIMCASHIN, 88 bytes)"]);
            var ph = Scalars("WFSCIMPHCU", b[$"$.lppCashIn[{i}].lppPhysical[0] (WFSCIMPHCU, 51 bytes)"]);
            ph["lpPhysicalPositionName"] = System.Text.Encoding.ASCII.GetString(b[$"$.lppCashIn[{i}].lppPhysical[0].lpPhysicalPositionName (string)"]).TrimEnd('\0');
            u["lppPhysical"] = new List<object?> { ph };
            units.Add(u);
        }

        return new Dictionary<string, object?> { ["usCount"] = 10L, ["lppCashIn"] = units };
    }

    private static IReadOnlyList<CimCashUnitView> Units() => CimCashUnitCapture.MapUnits(Tree(), Defs);

    private static CimCashUnitView Unit(int logical) => Units().Single(u => u.LogicalId == logical);

    [Fact]
    public void The_confirmed_units_5_8_9_10_match_the_dn_native_values_row_by_row()
    {
        var native = DnNativeComparison.ParseNative(File.ReadAllText(Path.Combine(Evidence("DN200V-StageB"), "dn-confirmed-units.json")));
        var rows = DnNativeComparison.Compare(Units(), native);

        Assert.DoesNotContain(rows, r => r.Result == "Mismatch" || r.Result == "Missing in Explorer");
        foreach (var n in native)
        {
            var mine = rows.Where(r => r.Unit == $"#{n.LogicalId}").ToList();
            Assert.Contains(mine, r => r.Field == "physicalId" && r.Result == "Match" && r.Native == n.PhysicalId);
            Assert.Contains(mine, r => r.Field == "noteCount" && r.Result == "Match");
            Assert.Contains(mine, r => r.Field == "status" && r.Result == "Match");
        }

        foreach (var id in new[] { 8, 9, 10 })
        {
            Assert.Contains(rows, r => r.Unit == $"#{id}" && r.Field == "currency" && r.Result == "Match" && r.Native == "AED");
            Assert.Contains(rows, r => r.Unit == $"#{id}" && r.Field == "denomination" && r.Result == "Match");
        }

        // the units that were not confirmed are reported as such, never as matches
        foreach (var id in new[] { 1, 2, 3, 4, 6, 7 })
        {
            Assert.Contains(rows, r => r.Unit == $"#{id}" && r.Field == "unit" && r.Result == "Not in native input");
        }
    }

    [Theory]
    [InlineData(5, "69736", null, null, 57L, "STATCUOK")]
    [InlineData(8, "69737", "AED", 100L, 4L, "STATCULOW")]
    [InlineData(9, "69738", "AED", 500L, 4L, "STATCULOW")]
    [InlineData(10, "69739", "AED", 1000L, 0L, "STATCUEMPTY")]
    public void The_confirmed_units_decode_to_the_confirmed_values(int logical, string physicalId, string? currency, long? denomination, long noteCount, string status)
    {
        var u = Unit(logical);
        Assert.Equal(logical, u.LogicalId);
        Assert.Equal(physicalId, Assert.Single(u.PhysicalUnits).PhysicalId);
        Assert.Equal(currency, u.Currency);
        Assert.Equal(denomination, u.Denomination);
        Assert.Equal(noteCount, u.NoteCount);
        Assert.Equal(status, u.Status);
    }

    [Fact]
    public void Logical_numbers_and_physical_ids_are_different_things_and_physical_ids_repeat_across_logical_units()
    {
        var units = Units();
        Assert.Equal(Enumerable.Range(1, 10).Select(i => (long?)i).ToArray(), units.Select(u => u.LogicalId).ToArray());
        var physical = units.SelectMany(u => u.PhysicalUnits.Select(p => p.PhysicalId)).ToList();
        Assert.Equal(10, physical.Count);
        Assert.True(physical.Distinct().Count() < physical.Count);                 // 69736 is the physical id of several logical units
        Assert.Equal(new[] { 2L, 5, 6, 7 }.Select(i => (long?)i).ToArray(), units.Where(u => u.PhysicalUnits[0].PhysicalId == "69736").Select(u => u.LogicalId).ToArray());
    }

    [Fact]
    public void Unsupported_values_are_null_and_never_a_misleading_zero()
    {
        var units = Units();
        // ulValues is 0 on units 1 to 7 (mixed or not applicable): no denomination
        Assert.All(units.Where(u => u.LogicalId is >= 1 and <= 7), u => Assert.Null(u.Denomination));
        // retract cassettes (fwType 4: units 1 and 2) count retract operations, and unit 3 is STATCUNOVAL: no note count
        foreach (var id in new[] { 1, 2, 3 })
        {
            Assert.Null(Unit(id).NoteCount);
        }

        // a blank currency is null, not an empty string; no logical capacity exists in the 3.50 structure
        Assert.All(units.Where(u => u.LogicalId is <= 7), u => Assert.Null(u.Currency));
        Assert.All(units, u => Assert.Null(u.Capacity));
        // the raw values are still there for the inventory
        var inv = CimInventoryBuilder.Build(new CimCashUnitCaptureResult(DateTimeOffset.UnixEpoch, "DN_CimRm4V", 1303, CimCaptureStatus.Decoded, "t", true, 0, 1, null, null, [], [], Tree()), Defs, "t");
        Assert.Equal(0L, inv.LogicalUnits[0].RawFields["ulValues"]);
        Assert.Equal(0L, inv.LogicalUnits[0].RawFields["ulCount"]);
    }

    [Fact]
    public void The_cdm_type_values_and_position_names_describe_what_each_unit_is_without_assuming_denominations()
    {
        var inv = CimInventoryBuilder.Build(new CimCashUnitCaptureResult(DateTimeOffset.UnixEpoch, "DN_CimRm4V", 1303, CimCaptureStatus.Decoded, "t", true, 0, 1, null, null, [], [], Tree()), Defs, "t");
        string Role(int logical) => $"{inv.LogicalUnits[logical - 1].TypeLabel}/{inv.LogicalUnits[logical - 1].CdmTypeLabel}/{inv.LogicalUnits[logical - 1].PhysicalUnits[0].PositionName}";
        Assert.Equal("TYPERETRACTCASSETTE/CDM_TYPERETRACTCASSETTE/HEADUNIT.RET", Role(1));
        Assert.Equal("TYPERETRACTCASSETTE/Raw(0)/SLOT5.RET", Role(2));
        Assert.Equal("TYPERECYCLING/CDM_TYPERECYCLING/SLOT4", Role(3));
        Assert.Equal("TYPECASHIN/Raw(0)/HEADUNIT", Role(4));
        Assert.Equal("TYPECASHIN/Raw(0)/SLOT5", Role(5));
        Assert.Equal("TYPECDMSPECIFIC/CDM_TYPERETRACTCASSETTE/COMPARTMENT1.RET", Role(6));
        Assert.Equal("TYPECDMSPECIFIC/CDM_TYPEREJECTCASSETTE/COMPARTMENT1.REJ", Role(7));
        foreach (var n in new[] { 8, 9, 10 })
        {
            Assert.Equal("TYPECDMSPECIFIC/CDM_TYPEBILLCASSETTE/SLOT" + (n - 7), Role(n));
        }
    }

    [Fact]
    public void Unit_4_reports_a_logical_status_that_differs_from_its_physical_status_and_both_are_kept()
    {
        var inv = CimInventoryBuilder.Build(new CimCashUnitCaptureResult(DateTimeOffset.UnixEpoch, "DN_CimRm4V", 1303, CimCaptureStatus.Decoded, "t", true, 0, 1, null, null, [], [], Tree()), Defs, "t");
        var u = inv.LogicalUnits[3];
        Assert.Equal("STATCUOK", u.StatusLabel);
        Assert.Equal("STATCUEMPTY", u.PhysicalUnits[0].StatusLabel);   // not explained by the structure: needs the DN native view before it is called right or wrong
    }

    [Fact]
    public void The_note_list_of_confirmed_unit_5_adds_up_to_its_confirmed_note_count()
    {
        // an independent check of the ulCount offset: the per-note counts (WFSCIMNOTENUMBER) sum to the count the operator confirmed on the DN (57)
        var b = Blocks();
        var list = LayoutBlockReader.ReadScalars(Defs.Layout!, "WFSCIMNOTENUMBERLIST", b["$.lppCashIn[4].lpNoteNumberList (WFSCIMNOTENUMBERLIST, 6 bytes)"]);
        Assert.Equal(3L, list["usNumOfNoteNumbers"]);
        long sum = 0;
        var ids = new List<long>();
        for (var k = 0; k < 3; k++)
        {
            var n = LayoutBlockReader.ReadScalars(Defs.Layout!, "WFSCIMNOTENUMBER", b[$"$.lppCashIn[4].lpNoteNumberList.lppNoteNumber[{k}] (WFSCIMNOTENUMBER, 6 bytes)"]);
            ids.Add((long)n["usNoteID"]!);
            sum += (long)n["ulCount"]!;
        }

        Assert.Equal(57, sum);
        Assert.Equal(new long[] { 263, 265, 271 }, ids);   // note ids only; turning them into denominations needs WFS_INF_CIM_BANKNOTE_TYPES
    }
}
