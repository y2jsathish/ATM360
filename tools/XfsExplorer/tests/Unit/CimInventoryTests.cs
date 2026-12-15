using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

/// <summary>Inventory-only view: logical numbers (usNumber) and physical ids listed separately, raw values kept, labelled unverified, no DN values file needed.</summary>
public class CimInventoryTests
{
    private static CimDefinitions Defs => CimDefinitions.Load(Path.Combine(SafetyTests.FindRepoRoot(), "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json"));

    private static CimCashUnitCaptureResult Decoded(Dictionary<string, object?> tree) =>
        new(DateTimeOffset.UnixEpoch, "CIM30", 1303, CimCaptureStatus.Decoded, "test", true, 0, 1, null, new DeepRawCapture([new RawRegion(1, "$", 0, 2, false, "0000  00 00")], ["n"]), [], [], tree);

    private static Dictionary<string, object?> Unit(long? number, string unitText, long type, long item, long status, string cur, params (string Id, string Pos, long Status)[] phys) => new()
    {
        ["usNumber"] = number, ["fwType"] = type, ["fwItemType"] = item, ["cUnitID"] = unitText, ["cCurrencyID"] = cur, ["usStatus"] = status, ["usNumPhysicalCUs"] = (long)phys.Length,
        ["ulCount"] = 7L, ["lppPhysical"] = phys.Select(p => (object?)new Dictionary<string, object?> { ["cUnitID"] = p.Id, ["lpPhysicalPositionName"] = p.Pos, ["usPStatus"] = p.Status, ["ulCount"] = 3L }).ToList(),
    };

    private static Dictionary<string, object?> Tree(params Dictionary<string, object?>[] units) => new() { ["usCount"] = (long)units.Length, ["lppCashIn"] = units.Cast<object?>().ToList() };

    [Fact]
    public void Logical_numbers_are_listed_as_received_and_are_not_assumed_sequential()
    {
        var inv = CimInventoryBuilder.Build(Decoded(Tree(Unit(5, "A", 2, 16, 0, "AED"), Unit(2, "B", 1, 4, 3, "   "), Unit(9, "C", 6, 0, 4, "AED"))), Defs, "t");
        Assert.Equal(new long?[] { 5, 2, 9 }, inv.LogicalUnits.Select(u => u.LogicalNumber).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, inv.LogicalUnits.Select(u => u.Index).ToArray());
        Assert.DoesNotContain(inv.Diagnostics, d => d.Severity == "Warning");
        Assert.Contains(inv.Diagnostics, d => d.Message.Contains("not assumed to be sequential", StringComparison.Ordinal));
    }

    [Fact]
    public void A_duplicate_or_missing_logical_number_is_reported_not_repaired()
    {
        var inv = CimInventoryBuilder.Build(Decoded(Tree(Unit(3, "A", 2, 1, 0, "AED"), Unit(3, "B", 2, 1, 0, "AED"), Unit(null, "C", 2, 1, 0, "AED"))), Defs, "t");
        Assert.Equal(new long?[] { 3, 3, null }, inv.LogicalUnits.Select(u => u.LogicalNumber).ToArray());
        Assert.Contains(inv.Diagnostics, d => d.Severity == "Warning" && d.Message.StartsWith("Logical number 3 is reported by 2 units", StringComparison.Ordinal));
        Assert.Contains(inv.Diagnostics, d => d.Severity == "Warning" && d.Message.Contains("no logical number", StringComparison.Ordinal));
    }

    [Fact]
    public void Physical_ids_are_kept_separate_from_the_logical_number_and_the_logical_unit_text()
    {
        var inv = CimInventoryBuilder.Build(Decoded(Tree(Unit(4, "08726", 2, 16, 0, "AED", ("69736", "POS-A", 0), ("69737", "POS-B", 4)))), Defs, "t");
        var u = Assert.Single(inv.LogicalUnits);
        Assert.Equal(4, u.LogicalNumber);
        Assert.Equal("08726", u.LogicalUnitIdText);
        Assert.Equal(new[] { "69736", "69737" }, u.PhysicalUnits.Select(p => p.PhysicalUnitId).ToArray());
        Assert.Equal("POS-A", u.PhysicalUnits[0].PositionName);
        Assert.Equal("STATCUEMPTY", u.PhysicalUnits[1].StatusLabel);
        Assert.Equal("TYPECASHIN", u.TypeLabel);
        var text = CimInventoryExport.ToText(inv);
        Assert.Contains("4 | TYPECASHIN | STATCUOK | AED | 08726 | 69736, 69737", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Raw_values_are_preserved_and_everything_is_labelled_unverified()
    {
        var inv = CimInventoryBuilder.Build(Decoded(Tree(Unit(1, "A", 6, 0, 0, "AED", ("P", "X", 0)))), Defs, "1.2.3");
        var u = inv.LogicalUnits[0];
        Assert.Equal(0L, u.RawFields["fwItemType"]);       // raw zero is kept as zero
        Assert.Equal(7L, u.RawFields["ulCount"]);          // raw scalars are carried through unchanged
        Assert.Equal(3L, u.PhysicalUnits[0].RawFields["ulCount"]);
        Assert.False(u.RawFields.ContainsKey("lppPhysical")); // pointers are not scalars
        Assert.StartsWith("UNVERIFIED against DN diagnostics", inv.Verification, StringComparison.Ordinal);
        var json = CimInventoryExport.ToJson(inv);
        Assert.Contains("UNVERIFIED against DN diagnostics", json, StringComparison.Ordinal);
        Assert.Contains("\"RawBlocks\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Diagnostics\"", json, StringComparison.Ordinal);
        Assert.Equal("1.2.3", inv.ToolVersion);
    }

    [Fact]
    public void A_capture_that_was_not_decoded_gives_no_units_and_a_clear_warning()
    {
        var raw = new CimCashUnitCaptureResult(DateTimeOffset.UnixEpoch, "CIM30", 1303, CimCaptureStatus.QueryFailed, "x", true, -19, 1, null, null, [], [new DecodeDiagnostic("$", "Error", "InvalidCategory")], null);
        var inv = CimInventoryBuilder.Build(raw, Defs, "t");
        Assert.Empty(inv.LogicalUnits);
        Assert.Contains(inv.Diagnostics, d => d.Message.Contains("No inventory was produced", StringComparison.Ordinal));
        Assert.Contains(inv.Diagnostics, d => d.Message == "InvalidCategory");   // the decoding diagnostics are preserved
    }

    [Fact]
    public void A_declared_count_that_differs_from_the_decoded_units_is_reported()
    {
        var tree = Tree(Unit(1, "A", 2, 1, 0, "AED"));
        tree["usCount"] = 3L;
        var inv = CimInventoryBuilder.Build(Decoded(tree), Defs, "t");
        Assert.Equal(3, inv.DeclaredUnitCount);
        Assert.Contains(inv.Diagnostics, d => d.Message.Contains("declares 3 unit(s) but 1", StringComparison.Ordinal));
    }

    [Fact]
    public void The_real_native_decoder_feeds_the_inventory_with_non_sequential_numbers()
    {
        using var g = new NativeGraph();
        nint Str(string s) => g.Alloc([.. System.Text.Encoding.ASCII.GetBytes(s), 0]);
        nint Phcu(string id) => g.Alloc(new Packed().Ptr(Str("POS-" + id)).Chars(id, 5).U32(0).U32(5).U32(0).U16(0).U32(0).Ptr(0).U32(0).U32(0).U32(0).U32(0).U32(0).ToArray());
        nint Table(params nint[] p) => g.Alloc(p.Aggregate(new Packed(), (b, x) => b.Ptr(x)).ToArray());
        nint Cash(int number, string id, string phys) => g.Alloc(new Packed().U16(number).U32(2).U32(1).Chars(id, 5).Chars("AED", 3).U32(0).U32(0).U32(5).U32(0).U16(0).U32(0).Ptr(0).U16(1)
            .Ptr(Table(Phcu(phys))).Ptr(0).Ptr(0).U16(0).Ptr(0).U32(0).U32(0).U32(0).U32(0).U32(0).U32(0).ToArray());
        var root = g.Alloc(new Packed().U16(3).Ptr(Table(Cash(40, "L0040", "P0001"), Cash(7, "L0007", "P0002"), Cash(23, "L0023", "P0003"))).ToArray());

        var defs = Defs;
        var outcome = new NativeLayoutDecoder(g).Decode(root, defs.Layout!, defs.Plausibility);
        Assert.False(outcome.HasErrors);
        var result = Decoded((Dictionary<string, object?>)outcome.Root!);
        var inv = CimInventoryBuilder.Build(result, defs, "t");
        Assert.Equal(new long?[] { 40, 7, 23 }, inv.LogicalUnits.Select(u => u.LogicalNumber).ToArray());
        Assert.Equal(new[] { "P0001", "P0002", "P0003" }, inv.LogicalUnits.Select(u => u.PhysicalUnits[0].PhysicalUnitId).ToArray());
        Assert.Equal("POS-P0002", inv.LogicalUnits[1].PhysicalUnits[0].PositionName);
    }
}
