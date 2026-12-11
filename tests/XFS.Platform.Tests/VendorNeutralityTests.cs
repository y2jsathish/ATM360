using System.Text.RegularExpressions;

namespace Atm360.Xfs.Platform.Tests;

/// <summary>
/// Rule 5 guard: business logic is profile-driven. Production code must not branch on a concrete vendor
/// (<c>== VendorType.NCR</c>, <c>case VendorType.Hyosung</c>, <c>is VendorType.GRG</c>). Vendor-specific behaviour belongs in a profile or adapter.
/// </summary>
public sealed partial class VendorNeutralityTests
{
    // Files where naming a vendor is the point: profile definitions, adapter registration, lab/simulator catalogues.
    private static readonly string[] Allowed =
    [
        "XFS.Platform/Profiles/", "ATM.Devices.Vendors/Adapters.cs", "ATM.Devices.Vendors/VendorProfile.cs",
        "ATM360.VendorCertification/Model.cs", "ATM360.XfsSimulator/",
    ];

    [GeneratedRegex(@"(==|!=|\bis\b|\bis not\b|\bcase)\s+VendorType\.(DieboldNixdorf|NCR|Hyosung|GRG|OKI)\b|VendorType\.(DieboldNixdorf|NCR|Hyosung|GRG|OKI)\s*(==|!=)")]
    private static partial Regex Branch();

    [Fact]
    public void Production_code_does_not_branch_on_a_concrete_vendor()
    {
        var root = FindRepoRoot();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = file.Replace('\\', '/');
            if (rel.Contains("/obj/") || rel.Contains("/bin/") || Allowed.Any(rel.Contains))
            {
                continue;
            }

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (Branch().IsMatch(lines[i]))
                {
                    offenders.Add($"{rel}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Vendor branching outside profiles:\n" + string.Join('\n', offenders));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("ATM360.sln not found above the test binaries.");
    }
}
