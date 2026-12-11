using System.Text;
using System.Text.Json;
using Atm360.Devices;

namespace Atm360.VendorCertification;

/// <summary>The vendor-lab folder: scaffolding, loading and saving. Plain files so evidence and results are reviewable in source control.</summary>
public sealed class Lab(string root)
{
    public string Root { get; } = root;

    /// <summary>
    /// Evidence folders created for every vendor. "evidence" is the original catch-all (test-case attachments referenced by results.json);
    /// the others hold what the XFS Explorer exports: Environment (environment snapshots), Registry (XFS registry dumps), StatusCaptures and
    /// EventCaptures (raw status and event captures), Mappings (observed raw-to-canonical tables), Certification (checklists, results),
    /// Firmware (version inventory), Screenshots, ValidationReports (signed-off reports).
    /// </summary>
    public static IReadOnlyList<string> EvidenceFolders { get; } =
        ["evidence", "Environment", "Registry", "StatusCaptures", "EventCaptures", "Mappings", "Certification", "Firmware", "Screenshots", "ValidationReports"];

    public string VendorDir(VendorType v) => Path.Combine(Root, Vendors.Folder(v));

    public AcceptanceCriteria LoadCriteria()
    {
        var p = Path.Combine(Root, "acceptance-criteria.json");
        return File.Exists(p) ? JsonSerializer.Deserialize<AcceptanceCriteria>(File.ReadAllText(p), Json.Options) ?? new AcceptanceCriteria() : new AcceptanceCriteria();
    }

    public VendorResults? LoadResults(VendorType v)
    {
        var p = Path.Combine(VendorDir(v), "results.json");
        return File.Exists(p) ? JsonSerializer.Deserialize<VendorResults>(File.ReadAllText(p), Json.Options) : null;
    }

    public PilotResult? LoadPilot(VendorType v)
    {
        var p = Path.Combine(VendorDir(v), "pilot.json");
        return File.Exists(p) ? JsonSerializer.Deserialize<PilotResult>(File.ReadAllText(p), Json.Options) : null;
    }

    public void SaveResults(VendorResults r) => File.WriteAllText(Path.Combine(VendorDir(r.Vendor), "results.json"), JsonSerializer.Serialize(r, Json.Options) + "\n");

    public static VendorResults Template(VendorType v) => new(
        v,
        new LabEnvironment(null, null, null, null, null, null),
        Enum.GetValues<CertDevice>(),
        Catalog.For(v).Select(c => new CaseResult(c.Id, Outcome.NotRun, null, null, null, null, [])).ToList(),
        Matrices.Capability.Where(c => c.Support != MonitorSupport.NotMonitored).Select(c => new CapabilityRecord(c.Device, c.Capability, CapabilityState.Unconfirmed, null)).ToList());

    /// <summary>Creates the folder layout. Generated files (test cases, procedure, README) are always rewritten; results and pilot files are never overwritten.</summary>
    public void Scaffold()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "acceptance-criteria.json"), JsonSerializer.Serialize(new AcceptanceCriteria(), Json.Options) + "\n");
        foreach (var v in Vendors.All)
        {
            var dir = VendorDir(v);
            foreach (var folder in EvidenceFolders)
            {
                Directory.CreateDirectory(Path.Combine(dir, folder));
                var keep = Path.Combine(dir, folder, ".gitkeep");
                if (!File.Exists(keep))
                {
                    File.WriteAllText(keep, string.Empty);
                }
            }

            var cases = Catalog.For(v);
            File.WriteAllText(Path.Combine(dir, "testcases.json"), JsonSerializer.Serialize(cases, Json.Options) + "\n");
            File.WriteAllText(Path.Combine(dir, "procedure.md"), Procedure(v, cases));
            File.WriteAllText(Path.Combine(dir, "README.md"), Readme(v));
            var results = Path.Combine(dir, "results.json");
            if (!File.Exists(results))
            {
                SaveResults(Template(v));
            }

            var pilot = Path.Combine(dir, "pilot.json");
            if (!File.Exists(pilot))
            {
                File.WriteAllText(pilot, JsonSerializer.Serialize(new PilotResult(0, null, null, 0, 0, 0, null), Json.Options) + "\n");
            }
        }
    }

    private static string Readme(VendorType v) => $"""
        # {Vendors.Display(v)} certification lab

        Everything for certifying ATM360 against {Vendors.Display(v)} hardware lives in this folder.

        | File | Purpose |
        |---|---|
        | `procedure.md` | Human-readable test procedure, generated from the catalogue. Do not edit by hand; run `init` to regenerate. |
        | `testcases.json` | The same cases as data. |
        | `results.json` | **You edit this.** One entry per case: outcome, tester, time, evidence, notes. Fill the `environment` block first. |
        | `pilot.json` | Field pilot figures (ATM count, dates, mismatches, false alerts, missed faults). |
        | `evidence/` | Traces, logs, API captures, screenshots. Add files with `add-evidence` so the SHA-256 is recorded. |

        ## Working rules
        1. Fill `environment` (ATM model, firmware, XFS manager, SP, Windows, ATM360 build) before running anything.
        2. Set `devicesInScope` to the device types physically fitted. Cases for other devices become NotApplicable.
        3. Run each case, then record the outcome. A Pass or Fail needs a tester, a time and every evidence kind the case lists. A Fail needs a defect reference.
        4. NotApplicable and Blocked need a written reason.
        5. Never put PINs, key material, track data or full card numbers in evidence. Case PN-004 checks this; any hit is a Critical defect.
        6. `validate` checks structure and evidence hashes. `report` produces the workbook, report and dashboard.
        """;

    private static string Procedure(VendorType v, IReadOnlyList<TestCase> cases)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(Vendors.Display(v)).AppendLine(" certification procedure").AppendLine();
        sb.AppendLine("Generated from the catalogue. Mandatory cases must all pass for certification.").AppendLine();
        foreach (var group in cases.GroupBy(c => c.Device))
        {
            sb.Append("## ").AppendLine(group.Key?.ToString() ?? "Vendor level").AppendLine();
            foreach (var c in group)
            {
                sb.Append("### ").Append(c.Id).Append(" ").AppendLine(c.Title).AppendLine();
                sb.Append("- Category: ").Append(c.Category).Append(" | ").Append(c.Mandatory ? "Mandatory" : "Recommended").Append(" | Severity: ").Append(c.Severity).Append(" | ATM360 monitoring: ").AppendLine(c.Support.ToString());
                sb.AppendLine("- Preconditions:");
                foreach (var p in c.Preconditions)
                {
                    sb.Append("  - ").AppendLine(p);
                }

                sb.AppendLine("- Steps:");
                var n = 1;
                foreach (var s in c.Steps)
                {
                    sb.Append("  ").Append(n++).Append(". ").AppendLine(s);
                }

                sb.Append("- Expected: ").AppendLine(c.Expected);
                sb.Append("- Pass criteria: ").AppendLine(c.PassCriteria);
                sb.Append("- Evidence required: ").AppendLine(string.Join(", ", c.Evidence)).AppendLine();
            }
        }

        return sb.ToString();
    }
}
