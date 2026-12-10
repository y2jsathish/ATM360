using System.Text.Json;
using Atm360.Devices;

namespace Atm360.VendorCertification;

public static class Program
{
    private const string Usage = """
        ATM360.VendorCertification <command> [options]

          init          --root <dir>                       create vendor-lab folders, test cases, procedures and blank results (never overwrites results.json or pilot.json)
          validate      --root <dir> [--vendor DN] [--require certified|conditional]
                                                           check results and evidence; exit 0 ok, 1 verdict below --require, 2 data or evidence problems
          report        --root <dir> [--out <dir>]         write VendorCertificationReport.xlsx, dashboard/index.html and summary.json from the recorded results
          workbook      --root <dir> [--out <dir>]         write the blank VendorCertificationWorkbook.xlsx
          add-evidence  --root <dir> --vendor DN --case DN-CR-003 --kind XfsTrace --file <path>
                                                           copy a file into the vendor's evidence folder and record its SHA-256 in results.json
        """;

    public static int Main(string[] args)
    {
        try
        {
            return Run(args, Console.Out, Console.Error);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    public static int Run(string[] args, TextWriter o, TextWriter e)
    {
        if (args.Length == 0)
        {
            e.WriteLine(Usage);
            return 2;
        }

        var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i + 1 < args.Length; i += 2)
        {
            opt[args[i].TrimStart('-')] = args[i + 1];
        }

        if (!opt.TryGetValue("root", out var root))
        {
            e.WriteLine("--root is required.\n" + Usage);
            return 2;
        }

        var lab = new Lab(root);
        switch (args[0].ToLowerInvariant())
        {
            case "init":
                lab.Scaffold();
                o.WriteLine($"Scaffolded {Vendors.All.Count} vendor folders under {root}.");
                return 0;

            case "validate":
                return Validate(lab, opt, o);

            case "report":
            {
                var states = Reports.Load(lab);
                var outDir = opt.GetValueOrDefault("out", root);
                Reports.WriteWorkbook(states, Path.Combine(outDir, "VendorCertificationReport.xlsx"), "ATM360 vendor certification report");
                Directory.CreateDirectory(Path.Combine(outDir, "dashboard"));
                File.WriteAllText(Path.Combine(outDir, "dashboard", "index.html"), Reports.Dashboard(states, DateTimeOffset.UtcNow));
                File.WriteAllText(Path.Combine(outDir, "summary.json"), Reports.SummaryJson(states) + "\n");
                o.WriteLine($"Report written to {outDir}.");
                return 0;
            }

            case "workbook":
            {
                var states = Reports.Load(lab, blank: true);
                var outDir = opt.GetValueOrDefault("out", root);
                Reports.WriteWorkbook(states, Path.Combine(outDir, "VendorCertificationWorkbook.xlsx"), "ATM360 vendor certification workbook (blank)");
                o.WriteLine($"Workbook written to {outDir}.");
                return 0;
            }

            case "add-evidence":
                return AddEvidence(lab, opt, o, e);

            default:
                e.WriteLine(Usage);
                return 2;
        }
    }

    private static int Validate(Lab lab, Dictionary<string, string> opt, TextWriter o)
    {
        var states = Reports.Load(lab);
        if (opt.TryGetValue("vendor", out var only))
        {
            var v = Vendors.FromFolder(only);
            states = states.Where(s => s.Vendor == v).ToList();
        }

        var require = opt.GetValueOrDefault("require", string.Empty).ToLowerInvariant() switch
        {
            "certified" => Verdict.Certified,
            "conditional" => Verdict.Conditional,
            _ => (Verdict?)null,
        };

        var dataProblems = false;
        var belowBar = false;
        foreach (var s in states)
        {
            var v = s.Verdict;
            o.WriteLine($"{Vendors.Display(s.Vendor),-16} {v.Verdict,-13} pass {v.Pass}/{v.Applicable}, mandatory open {v.MandatoryOpen}/{v.MandatoryTotal}, data issues {v.DataIssues.Count}");
            foreach (var i in v.DataIssues)
            {
                o.WriteLine("    issue:   " + i);
            }

            foreach (var b in v.Blockers.Take(5))
            {
                o.WriteLine("    blocker: " + b);
            }

            dataProblems |= v.DataIssues.Count > 0;
            belowBar |= require is { } r && v.Verdict < r;
        }

        return dataProblems ? 2 : belowBar ? 1 : 0;
    }

    private static int AddEvidence(Lab lab, Dictionary<string, string> opt, TextWriter o, TextWriter e)
    {
        if (!opt.TryGetValue("vendor", out var vs) || !opt.TryGetValue("case", out var caseId) || !opt.TryGetValue("kind", out var ks) || !opt.TryGetValue("file", out var file))
        {
            e.WriteLine("--vendor, --case, --kind and --file are required.");
            return 2;
        }

        var vendor = Vendors.FromFolder(vs);
        if (!Enum.TryParse<EvidenceKind>(ks, true, out var kind))
        {
            e.WriteLine($"Unknown evidence kind '{ks}'. Use {string.Join(", ", Enum.GetNames<EvidenceKind>())}.");
            return 2;
        }

        var results = lab.LoadResults(vendor) ?? throw new InvalidOperationException("No results.json. Run init first.");
        var existing = results.Results.FirstOrDefault(r => r.CaseId == caseId) ?? throw new ArgumentException($"Case '{caseId}' is not in {Vendors.Folder(vendor)}'s results.");
        if (!File.Exists(file))
        {
            throw new IOException($"File '{file}' does not exist.");
        }

        var dest = Path.Combine(lab.VendorDir(vendor), "evidence", caseId + "-" + Path.GetFileName(file));
        File.Copy(file, dest, overwrite: true);
        var rel = "evidence/" + Path.GetFileName(dest);
        var evidence = existing.Evidence.Where(x => x.Path != rel).Append(new EvidenceRef(kind, rel, Evidence.Hash(dest))).ToList();
        var updated = results with { Results = results.Results.Select(r => r.CaseId == caseId ? r with { Evidence = evidence } : r).ToList() };
        lab.SaveResults(updated);
        o.WriteLine($"Recorded {rel} for {caseId} ({kind}).");
        return 0;
    }
}
