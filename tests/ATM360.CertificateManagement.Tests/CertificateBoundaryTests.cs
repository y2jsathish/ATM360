using System.Reflection;
using System.Text.RegularExpressions;

namespace Atm360.CertificateManagement.Tests;

/// <summary>The register holds public facts. These tests keep private key material, passwords and financial concepts out of its model and script.</summary>
public class CertificateBoundaryTests
{
    private static readonly string[] Banned = ["private", "pfx", "p12", "pem", "password", "passphrase", "secret", "body", "raw", "cash", "card", "pin", "pan", "epp", "account", "balance", "transaction", "payment"];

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
    public void Model_has_no_key_material_or_financial_fields()
    {
        foreach (var t in typeof(CertificateRecord).Assembly.GetExportedTypes())
        {
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(Words(p.Name).Any(w => Banned.Contains(w)), $"{t.Name}.{p.Name} looks like key material, a secret or a financial field.");
            }
        }
    }

    [Fact]
    public void Script_has_no_such_columns_and_no_delete_grant_and_matches_the_enums()
    {
        var sql = File.ReadAllText(Path.Combine(Root(), "db", "24_Certificates.sql"));
        foreach (var m in Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|SMALLINT|TINYINT|NVARCHAR|VARCHAR|CHAR|DATETIME2|UNIQUEIDENTIFIER)", RegexOptions.Multiline).Select(m => m.Groups[1].Value))
        {
            Assert.False(Words(m).Any(w => Banned.Contains(w)), $"Column {m} looks like key material, a secret or a financial field.");
        }

        Assert.DoesNotMatch(new Regex(@"^\s*GRANT[^\r\n]*\bDELETE\b", RegexOptions.Multiline), sql);
        Assert.Contains("DENY DELETE", sql);
        Assert.Contains("-- 1 AgentClientAuth, 2 ServerTls, 3 CommandSigning, 4 Other", sql);
        Assert.Contains("-- 1 Active, 2 Superseded, 3 Revoked", sql);
        Assert.Contains("-- 1 Open, 2 InProgress, 3 Completed, 4 Cancelled", sql);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<CertificatePurpose>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3 }, Enum.GetValues<CertificateState>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Enum.GetValues<RenewalState>().Select(v => (byte)v).ToArray());
    }
}
