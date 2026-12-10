using System.Globalization;
using System.Security.Cryptography;
using Atm360.Devices;

namespace Atm360.VendorCertification;

public sealed record DeviceSummary(CertDevice? Device, int Total, int Pass, int Fail, int Blocked, int NotRun, int NotApplicable, int MandatoryOpen);

public sealed record VendorVerdict(
    VendorType Vendor,
    Verdict Verdict,
    int Applicable,
    int Pass,
    double PassRate,
    int MandatoryTotal,
    int MandatoryOpen,
    IReadOnlyList<DeviceSummary> Devices,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Conditions,
    IReadOnlyList<string> DataIssues);

public static class Evidence
{
    public static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    /// <summary>Checks every evidence reference: the file is inside the vendor's evidence folder, exists, and still has the recorded hash.</summary>
    public static IEnumerable<string> Verify(string vendorDir, VendorResults results)
    {
        var evidenceRoot = Path.GetFullPath(Path.Combine(vendorDir, "evidence"));
        foreach (var r in results.Results)
        {
            foreach (var e in r.Evidence)
            {
                var full = Path.GetFullPath(Path.Combine(vendorDir, e.Path));
                if (!full.StartsWith(evidenceRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    yield return $"{r.CaseId}: evidence '{e.Path}' is outside the evidence folder.";
                }
                else if (!File.Exists(full))
                {
                    yield return $"{r.CaseId}: evidence file '{e.Path}' does not exist.";
                }
                else if (!string.Equals(Hash(full), e.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    yield return $"{r.CaseId}: evidence file '{e.Path}' has changed since it was recorded (hash mismatch).";
                }
            }
        }
    }
}

public static class Evaluator
{
    /// <summary>
    /// Applies the acceptance criteria. Verdict rules, in order:
    /// NotCertified when any applicable mandatory case is not a Pass, a Critical case failed, the environment is incomplete or the data is inconsistent.
    /// Conditional when mandatory cases all pass but the overall pass rate is below the bar, or the pilot is missing or short.
    /// Certified otherwise.
    /// </summary>
    public static VendorVerdict Evaluate(
        VendorType vendor,
        IReadOnlyList<TestCase> cases,
        VendorResults results,
        PilotResult? pilot,
        AcceptanceCriteria criteria,
        IEnumerable<string>? evidenceIssues = null)
    {
        var blockers = new List<string>();
        var conditions = new List<string>();
        var issues = new List<string>(evidenceIssues ?? []);
        var byId = cases.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var latest = new Dictionary<string, CaseResult>(StringComparer.Ordinal);

        foreach (var r in results.Results)
        {
            if (!byId.ContainsKey(r.CaseId))
            {
                issues.Add($"Result for unknown case '{r.CaseId}'.");
            }
            else if (!latest.TryAdd(r.CaseId, r))
            {
                issues.Add($"Duplicate result for case '{r.CaseId}'.");
            }
        }

        var env = results.Environment;
        var missing = new[]
        {
            (env.AtmModel, "ATM model"), (env.Firmware, "firmware"), (env.XfsManagerVersion, "XFS manager version"),
            (env.ServiceProviderVersion, "service provider version"), (env.WindowsVersion, "Windows version"), (env.Atm360Build, "ATM360 build"),
        }.Where(x => string.IsNullOrWhiteSpace(x.Item1)).Select(x => x.Item2).ToList();
        if (missing.Count > 0)
        {
            blockers.Add("Lab environment incomplete: " + string.Join(", ", missing) + ".");
        }

        var inScope = results.DevicesInScope.ToHashSet();
        var effective = new List<(TestCase Case, Outcome Outcome)>();
        foreach (var c in cases)
        {
            var outcome = latest.TryGetValue(c.Id, out var r) ? r.Outcome : Outcome.NotRun;
            if (c.Device is { } d && !inScope.Contains(d))
            {
                outcome = Outcome.NotApplicable;   // device not fitted at this vendor's lab
            }
            else if (latest.TryGetValue(c.Id, out var rr))
            {
                CheckResult(c, rr, criteria, issues);
            }

            effective.Add((c, outcome));
        }

        var applicable = effective.Where(x => x.Outcome != Outcome.NotApplicable).ToList();
        var pass = applicable.Count(x => x.Outcome == Outcome.Pass);
        var rate = applicable.Count == 0 ? 0 : (double)pass / applicable.Count;
        var mandatory = applicable.Where(x => x.Case.Mandatory).ToList();
        var mandatoryOpen = mandatory.Where(x => x.Outcome != Outcome.Pass).ToList();

        foreach (var (c, o) in mandatoryOpen)
        {
            blockers.Add($"{c.Id} ({c.Title}) is {o}.");
        }

        foreach (var (c, o) in applicable.Where(x => !x.Case.Mandatory && x.Case.Severity == Severity.Critical && x.Outcome == Outcome.Fail))
        {
            blockers.Add($"{c.Id} ({c.Title}) is {o} and Critical.");
        }

        if (issues.Count > 0)
        {
            blockers.Add($"{issues.Count} data or evidence issue(s); see the issue list.");
        }

        if (applicable.Count > 0 && rate < criteria.MinPassRate && mandatoryOpen.Count == 0)
        {
            conditions.Add(string.Create(CultureInfo.InvariantCulture, $"Pass rate {rate:P1} is below {criteria.MinPassRate:P0}."));
        }

        EvaluatePilot(pilot, criteria, conditions);

        var verdict = blockers.Count > 0 ? Verdict.NotCertified : conditions.Count > 0 ? Verdict.Conditional : Verdict.Certified;
        var devices = effective.GroupBy(x => x.Case.Device).OrderBy(g => g.Key is null ? -1 : (int)g.Key).Select(g => new DeviceSummary(
            g.Key,
            g.Count(),
            g.Count(x => x.Outcome == Outcome.Pass),
            g.Count(x => x.Outcome == Outcome.Fail),
            g.Count(x => x.Outcome == Outcome.Blocked),
            g.Count(x => x.Outcome == Outcome.NotRun),
            g.Count(x => x.Outcome == Outcome.NotApplicable),
            g.Count(x => x.Case.Mandatory && x.Outcome is not (Outcome.Pass or Outcome.NotApplicable)))).ToList();

        return new VendorVerdict(vendor, verdict, applicable.Count, pass, rate, mandatory.Count, mandatoryOpen.Count, devices, blockers, conditions, issues);
    }

    private static void CheckResult(TestCase c, CaseResult r, AcceptanceCriteria criteria, List<string> issues)
    {
        if (r.Outcome is Outcome.Pass or Outcome.Fail)
        {
            if (string.IsNullOrWhiteSpace(r.Tester) || r.ExecutedUtc is null)
            {
                issues.Add($"{c.Id}: {r.Outcome} without a tester and execution time.");
            }

            var have = r.Evidence.Select(e => e.Kind).ToHashSet();
            var lacking = c.Evidence.Where(k => !have.Contains(k)).ToList();
            if (lacking.Count > 0)
            {
                issues.Add($"{c.Id}: {r.Outcome} but evidence missing: {string.Join(", ", lacking)}.");
            }
        }

        if (r.Outcome == Outcome.Fail && string.IsNullOrWhiteSpace(r.DefectRef))
        {
            issues.Add($"{c.Id}: Fail without a defect reference.");
        }

        if (r.Outcome is Outcome.NotApplicable or Outcome.Blocked && (r.Notes?.Trim().Length ?? 0) < criteria.MinNotesLengthForNotApplicable)
        {
            issues.Add($"{c.Id}: {r.Outcome} needs a reason in the notes.");
        }
    }

    private static void EvaluatePilot(PilotResult? p, AcceptanceCriteria c, List<string> conditions)
    {
        if (p is null || p.AtmCount == 0)
        {
            conditions.Add("No pilot results recorded.");
            return;
        }

        if (p.AtmCount < c.PilotMinAtms)
        {
            conditions.Add($"Pilot used {p.AtmCount} ATMs; at least {c.PilotMinAtms} required.");
        }

        if (p.Days < c.PilotMinDays)
        {
            conditions.Add(string.Create(CultureInfo.InvariantCulture, $"Pilot ran {p.Days:F1} days; at least {c.PilotMinDays:F0} required."));
        }

        if (p.AtmDays > 0)
        {
            if (p.StatusMismatches / p.AtmDays > c.PilotMaxMismatchesPerAtmDay)
            {
                conditions.Add(string.Create(CultureInfo.InvariantCulture, $"Status mismatches {p.StatusMismatches / p.AtmDays:F3} per ATM-day exceed {c.PilotMaxMismatchesPerAtmDay}."));
            }

            if (p.FalseAlerts / p.AtmDays > c.PilotMaxFalseAlertsPerAtmDay)
            {
                conditions.Add(string.Create(CultureInfo.InvariantCulture, $"False alerts {p.FalseAlerts / p.AtmDays:F3} per ATM-day exceed {c.PilotMaxFalseAlertsPerAtmDay}."));
            }
        }

        if (p.MissedFaults > c.PilotMaxMissedFaults)
        {
            conditions.Add($"{p.MissedFaults} real fault(s) were missed by ATM360 during the pilot; the limit is {c.PilotMaxMissedFaults}.");
        }
    }
}
