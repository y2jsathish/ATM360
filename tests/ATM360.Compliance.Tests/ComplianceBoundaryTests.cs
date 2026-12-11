using System.Reflection;
using System.Text.RegularExpressions;

namespace Atm360.Compliance.Tests;

/// <summary>Compliance reads fleet records and stores people's decisions. These tests keep financial and secret concepts out of the model, the controls and the script, and keep the project away from devices.</summary>
public class ComplianceBoundaryTests
{
    private static readonly string[] Banned = ["cash", "card", "pin", "pan", "epp", "account", "balance", "transaction", "dispense", "cassette", "iban", "cvv", "track2", "payment", "password", "secret", "private", "pfx"];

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
    public void Model_and_controls_have_no_financial_or_secret_words()
    {
        foreach (var t in typeof(ComplianceEngine).Assembly.GetExportedTypes())
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(Words(p.Name).Any(w => Banned.Contains(w)), $"{t.Name}.{p.Name} looks financial or secret.");
            }
        }

        foreach (var c in ComplianceEngine.Controls)
        {
            Assert.False(Words(c.Id + " " + c.Title + " " + c.Description).Any(w => Banned.Contains(w)), $"Control {c.Id} mentions a financial or secret concept.");
        }
    }

    [Fact]
    public void Project_reads_fleet_modules_only_and_never_references_devices_the_agent_or_the_gateway()
    {
        var csproj = File.ReadAllText(Path.Combine(Root(), "src", "Fleet", "ATM360.Compliance", "ATM360.Compliance.csproj"));
        var refs = Regex.Matches(csproj, "<ProjectReference\\s+Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.All(refs, r => Assert.StartsWith("..\\ATM360.", r, StringComparison.Ordinal));
        Assert.DoesNotContain(refs, r => r.Contains("Gateway", StringComparison.OrdinalIgnoreCase) || r.Contains("Agent", StringComparison.OrdinalIgnoreCase) || r.Contains("Xfs", StringComparison.OrdinalIgnoreCase) || r.Contains("Remote", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(ComplianceEngine).Assembly.GetReferencedAssemblies(), a => a.Name!.Contains("Gateway", StringComparison.OrdinalIgnoreCase) || a.Name.Contains("Agent", StringComparison.OrdinalIgnoreCase) || a.Name.StartsWith("XFS", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Script_has_no_such_columns_no_delete_grant_and_matches_the_enums()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "27_Compliance_Vendors.sql"));
        foreach (var m in Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|SMALLINT|TINYINT|NVARCHAR|VARCHAR|CHAR|BIT|FLOAT|DATETIME2|UNIQUEIDENTIFIER)", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
        {
            Assert.False(Words(m).Any(w => Banned.Contains(w)), $"Column {m} looks financial or secret.");
        }

        Assert.DoesNotMatch(new Regex(@"^\s*GRANT[^\r\n]*\bDELETE\b", RegexOptions.Multiline), sql);
        Assert.Contains("DENY DELETE", sql);
        Assert.Contains("-- 1 Pending, 2 Approved, 3 Rejected, 4 Revoked", sql);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<ExceptionState>().Select(v => (byte)v).ToArray());
    }

    [Fact]
    public void Control_ids_are_in_the_script_ready_form_and_severities_are_ordered()
    {
        Assert.All(ComplianceEngine.Controls, c => Assert.Matches("^[A-Z]+-[0-9]{3}$", c.Id));
        Assert.True(FindingSeverity.Critical > FindingSeverity.Major && FindingSeverity.Major > FindingSeverity.Warning && FindingSeverity.Warning > FindingSeverity.Info);
        Assert.True(ComplianceEngine.Controls.Max(c => c.Id.Length) <= 20);
    }
}
