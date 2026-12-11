using System.Reflection;
using System.Text.RegularExpressions;

namespace Atm360.Provisioning.Tests;

/// <summary>Workflows record people's confirmations and move asset state. These tests keep financial concepts out of the model, the checklists and the script, and the project away from devices.</summary>
public class CaseBoundaryTests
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
    public void Model_and_checklists_have_no_financial_words()
    {
        foreach (var t in typeof(WorkflowCase).Assembly.GetExportedTypes())
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(Words(p.Name).Any(w => Banned.Contains(w)), $"{t.Name}.{p.Name} looks financial or secret.");
            }
        }

        foreach (var kind in Enum.GetValues<CaseKind>())
        {
            foreach (var s in WorkflowTemplates.For(kind))
            {
                Assert.False(Words(s.Key + " " + s.Title).Any(w => Banned.Contains(w)), $"Step {s.Key} mentions a financial or secret concept.");
            }
        }
    }

    [Fact]
    public void Project_does_not_reference_devices_the_agent_or_the_gateway()
    {
        var csproj = File.ReadAllText(Path.Combine(Root(), "src", "Fleet", "ATM360.Provisioning", "ATM360.Provisioning.csproj"));
        var refs = Regex.Matches(csproj, "<ProjectReference\\s+Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(new[] { "..\\ATM360.AssetManagement\\ATM360.AssetManagement.csproj" }, refs.ToArray());
        Assert.DoesNotContain(typeof(WorkflowCase).Assembly.GetReferencedAssemblies(), a => a.Name!.Contains("Gateway", StringComparison.OrdinalIgnoreCase) || a.Name.Contains("Agent", StringComparison.OrdinalIgnoreCase) || a.Name.StartsWith("XFS", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Script_has_no_such_columns_no_delete_grant_and_matches_the_enums()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "25_Provisioning.sql"));
        foreach (var m in Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|SMALLINT|TINYINT|NVARCHAR|VARCHAR|CHAR|DATETIME2|UNIQUEIDENTIFIER)", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
        {
            Assert.False(Words(m).Any(w => Banned.Contains(w)), $"Column {m} looks financial or secret.");
        }

        Assert.DoesNotMatch(new Regex(@"^\s*GRANT[^\r\n]*\bDELETE\b", RegexOptions.Multiline), sql);
        Assert.Contains("DENY DELETE", sql);
        Assert.Contains("-- 1 Provisioning, 2 Decommissioning", sql);
        Assert.Contains("-- 1 Open, 2 Approved, 3 Completed, 4 Cancelled", sql);
        Assert.Equal(new byte[] { 1, 2 }, Enum.GetValues<CaseKind>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<CaseState>().Select(v => (byte)v).ToArray());
    }

    [Fact]
    public void Step_keys_are_unique_and_the_checklists_are_not_empty()
    {
        foreach (var kind in Enum.GetValues<CaseKind>())
        {
            var steps = WorkflowTemplates.For(kind);
            Assert.NotEmpty(steps);
            Assert.Equal(steps.Count, steps.Select(s => s.Key).Distinct().Count());
        }
    }

    [Fact]
    public void Release_and_change_script_has_no_such_columns_no_delete_grant_and_matches_the_enums()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "26_Release_Change.sql"));
        foreach (var m in Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|SMALLINT|TINYINT|NVARCHAR|VARCHAR|CHAR|BIT|DATETIME2|UNIQUEIDENTIFIER)", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
        {
            Assert.False(Words(m).Any(w => Banned.Contains(w)), $"Column {m} looks financial or secret.");
        }

        Assert.DoesNotMatch(new Regex(@"^\s*GRANT[^\r\n]*\bDELETE\b", RegexOptions.Multiline), sql);
        Assert.Contains("DENY DELETE", sql);
        Assert.Contains("-- 1 Standard, 2 Normal, 3 Emergency", sql);
        Assert.Contains("-- 1 Draft, 2 Submitted, 3 Approved, 4 Rejected, 5 Implemented, 6 Failed, 7 Cancelled", sql);
        Assert.Contains("-- 1 Draft, 2 Approved, 3 InProgress, 4 Completed, 5 Halted, 6 Cancelled", sql);
        Assert.Contains("-- 1 Pending, 2 Active, 3 Done, 4 Failed", sql);
        Assert.Contains("-- 1 Firmware, 2 Baseline, 3 Other", sql);
        Assert.Equal(new byte[] { 1, 2, 3 }, Enum.GetValues<ChangeType>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7 }, Enum.GetValues<ChangeState>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, Enum.GetValues<ReleaseState>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<RingState>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3 }, Enum.GetValues<ReleaseItemKind>().Select(v => (byte)v).ToArray());
    }
}
