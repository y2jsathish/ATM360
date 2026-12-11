using System.Reflection;
using System.Text.RegularExpressions;

namespace Atm360.FirmwareManagement.Tests;

/// <summary>Firmware and baselines describe versions. They never carry a setting or field about cash, cards, PINs, keys or accounts, and nothing here can push anything to a terminal.</summary>
public class FirmwareBoundaryTests
{
    private static readonly string[] FinancialWords = ["cash", "card", "pin", "pan", "epp", "account", "balance", "transaction", "dispense", "cassette", "iban", "cvv", "track2", "payment", "denomination", "key", "password", "secret"];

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
    public void Model_has_no_financial_or_secret_fields()
    {
        foreach (var t in typeof(FirmwareImage).Assembly.GetExportedTypes())
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(Words(p.Name).Any(w => FinancialWords.Contains(w)), $"{t.Name}.{p.Name} looks financial or secret.");
            }
        }
    }

    [Fact]
    public void Script_has_no_such_columns_and_no_delete_grant()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "23_Firmware_Configuration.sql"));
        foreach (var m in Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|SMALLINT|TINYINT|NVARCHAR|VARCHAR|CHAR|DATETIME2|UNIQUEIDENTIFIER)", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
        {
            Assert.False(Words(m).Any(w => FinancialWords.Contains(w)), $"Column {m} looks financial or secret.");
        }

        Assert.DoesNotMatch(@"GRANT[^;]*\bDELETE\b", sql);
        Assert.Contains("DENY DELETE", sql);
        Assert.Contains("ApprovedBy <> CreatedBy", sql);
    }

    [Fact]
    public void Enum_values_match_the_script()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "23_Firmware_Configuration.sql"));
        Assert.Contains("-- 1 Draft, 2 Approved, 3 Deprecated, 4 Revoked", sql);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<ReleaseStatus>().Select(v => (byte)v).ToArray());
        Assert.Contains("1 SoftwareVersion, 2 FirmwareVersion", sql);
        Assert.Contains("1 Exactly, 2 AtLeast, 3 AtMost, 4 OneOf", sql);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<RuleOp>().Select(v => (byte)v).ToArray());
    }
}
