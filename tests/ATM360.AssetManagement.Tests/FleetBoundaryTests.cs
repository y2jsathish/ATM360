using System.Reflection;
using System.Text.RegularExpressions;

namespace Atm360.AssetManagement.Tests;

/// <summary>
/// Phase 18 records facts about machines and never acts on them. These tests fail the build if a fleet project is wired to anything that could reach a
/// device, or if the asset model grows a financial field. They scan every project under src/Fleet, so later Phase 18 projects are covered when they are added.
/// </summary>
public class FleetBoundaryTests
{
    // Project names a fleet project must never reference: the XFS layers, the device layers, the agent, and the gateway/agent halves of remote operations.
    // Fleet may reference ATM360.RemoteOperations (contracts) once 18G needs to create commands; creating a command is still gated by Phase 17.
    private static readonly string[] BannedReferences =
    [
        "XFS.Core", "XFS.Native", "XFS.Contracts", "XFS.Events", "ATM.Devices", "ATM.Agent", "ATM360.Agent", "ATM360.CommandGateway", "ATM360.RemoteOperations.Agent", "ATM360.ServiceManagement", "ATM360.AppManagement", "ATM360.SelfHealing",
    ];

    private static readonly string[] FinancialWords = ["cash", "card", "pin", "pan", "epp", "account", "balance", "transaction", "dispense", "cassette", "iban", "cvv", "track2", "payment"];

    [Fact]
    public void Fleet_projects_do_not_reference_device_or_agent_projects()
    {
        var fleetDir = Path.Combine(Repo.Root(), "src", "Fleet");
        var projects = Directory.GetFiles(fleetDir, "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(projects);
        foreach (var p in projects)
        {
            var text = File.ReadAllText(p);
            foreach (var r in Regex.Matches(text, "<(?:ProjectReference|PackageReference)\\s+Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value))
            {
                var name = Path.GetFileNameWithoutExtension(r.Replace('\\', '/'));
                foreach (var banned in BannedReferences)
                {
                    Assert.False(name.StartsWith(banned, StringComparison.OrdinalIgnoreCase), $"{Path.GetFileName(p)} references {name}; fleet projects must not reach devices or the agent.");
                }
            }
        }
    }

    [Fact]
    public void Fleet_sources_do_not_use_the_device_or_signing_namespaces()
    {
        var fleetDir = Path.Combine(Repo.Root(), "src", "Fleet");
        foreach (var f in Directory.GetFiles(fleetDir, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotMatch(@"using\s+(XFS|Atm\.Devices|Atm\.Agent|Atm360\.CommandGateway|Atm360\.RemoteOperations\.Agent)\b", text);
            Assert.DoesNotContain("CommandSigner", text);
        }
    }

    [Fact]
    public void Asset_model_has_no_financial_properties()
    {
        foreach (var t in typeof(Asset).Assembly.GetExportedTypes().Where(t => t.IsClass || t.IsValueType))
        {
            foreach (var prop in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var words = Regex.Split(Regex.Replace(prop.Name, "(?<=[a-z0-9])(?=[A-Z])", " "), "[^A-Za-z0-9]+").Select(w => w.ToLowerInvariant());
                Assert.False(words.Any(w => FinancialWords.Contains(w)), $"{t.Name}.{prop.Name} looks like a financial field; Phase 18 must not model one.");
            }
        }
    }

    [Fact]
    public void Fleet_database_script_has_no_financial_columns_and_no_delete_grant()
    {
        var sql = File.ReadAllText(Path.Combine(Repo.Root(), "db", "21_AssetRepository.sql"));
        var columns = Regex.Matches(sql, @"^\s{4}([A-Za-z][A-Za-z0-9]*)\s+(?:INT|BIGINT|TINYINT|NVARCHAR|VARCHAR|CHAR|BIT|DATETIME2|DECIMAL|UNIQUEIDENTIFIER|BINARY|ROWVERSION)", RegexOptions.Multiline).Select(m => m.Groups[1].Value);
        foreach (var c in columns)
        {
            var words = Regex.Split(Regex.Replace(c, "(?<=[a-z0-9])(?=[A-Z])", " "), "[^A-Za-z0-9]+").Select(w => w.ToLowerInvariant());
            Assert.False(words.Any(w => FinancialWords.Contains(w)), $"Column {c} looks financial.");
        }

        Assert.DoesNotMatch(@"GRANT[^;]*\bDELETE\b", sql);
    }
}
