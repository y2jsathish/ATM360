using System.Reflection;
using System.Text.RegularExpressions;

namespace Atm360.Inventory.Tests;

/// <summary>Inventory records parts and versions, never what a part holds or handles. These tests keep it that way (see also FleetBoundaryTests in the asset tests).</summary>
public class InventoryBoundaryTests
{
    private static readonly string[] FinancialWords = ["cash", "card", "pin", "pan", "epp", "account", "balance", "transaction", "dispense", "cassette", "iban", "cvv", "track2", "payment", "count", "level", "note", "notes", "denomination", "key"];

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("ATM360.sln was not found.");
    }

    private static IEnumerable<string> Words(string name) =>
        Regex.Split(Regex.Replace(name, "(?<=[a-z0-9])(?=[A-Z])", " "), "[^A-Za-z0-9]+").Where(w => w.Length > 0).Select(w => w.ToLowerInvariant());

    [Fact]
    public void Inventory_model_has_no_field_about_contents_or_money()
    {
        foreach (var t in typeof(InventoryReport).Assembly.GetExportedTypes())
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(Words(p.Name).Any(w => FinancialWords.Contains(w)), $"{t.Name}.{p.Name} looks like a field about contents or money.");
            }
        }
    }

    [Fact]
    public void Inventory_script_has_no_such_columns_and_no_delete_grant()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "22_Inventory.sql"));
        foreach (var m in Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|TINYINT|NVARCHAR|VARCHAR|BIT|DATETIME2)", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
        {
            Assert.False(Words(m).Any(w => FinancialWords.Contains(w)), $"Column {m} looks like contents or money.");
        }

        Assert.DoesNotMatch(@"GRANT[^;]*\bDELETE\b", sql);
        Assert.Contains("DENY DELETE", sql);
    }

    [Fact]
    public void Enum_values_match_the_script_and_the_device_class_table()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "22_Inventory.sql"));
        Assert.Contains("Kind BETWEEN 1 AND 6", sql);
        Assert.Equal(6, Enum.GetValues<SoftwareKind>().Length);
        var reference = File.ReadAllText(Path.Combine(Root(), "db", "01_Schemas_and_Reference.sql"));
        Assert.Contains("(1,'CardReader'),(2,'CashDispenser'),(3,'CashRecycler'),(4,'ReceiptPrinter'),(5,'PINPad'),(6,'SIU'),(7,'Other')", reference);
        Assert.Equal(7, Enum.GetValues<ComponentClass>().Length);
    }
}
