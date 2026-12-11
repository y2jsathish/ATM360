using Atm360.Devices;
using Atm360.Xfs.Platform.Profiles;

namespace Atm360.VendorCertification;

/// <summary>Everything a rule may look at for one vendor. <see cref="VendorDir"/> is the vendor's vendor-lab folder, or null when judging in memory.</summary>
public sealed record CertificationContext(
    VendorType Vendor,
    IReadOnlyList<TestCase> Cases,
    VendorResults Results,
    PilotResult? Pilot,
    AcceptanceCriteria Criteria,
    string? VendorDir);

public enum FindingKind
{
    /// <summary>Stops certification.</summary>
    Blocker,

    /// <summary>Limits the verdict to Conditional.</summary>
    Condition,

    /// <summary>A problem with the recorded data, reported with the other data issues; also blocks.</summary>
    DataIssue,
}

public sealed record CertificationFinding(string RuleId, FindingKind Kind, string Message);

/// <summary>One check on a vendor's lab results. Rules add findings to the evaluator's own verdict; they never remove any.</summary>
public interface ICertificationRule
{
    string Id { get; }

    string Description { get; }

    IEnumerable<CertificationFinding> Evaluate(CertificationContext context);
}

/// <summary>Supplies the rules for a vendor. A vendor-specific rule is added here, not inside the evaluator.</summary>
public interface ICertificationProvider
{
    IReadOnlyList<ICertificationRule> RulesFor(VendorType vendor);
}

/// <summary>Runs the evaluator, then the provider's rules, and merges the findings into one verdict.</summary>
public interface ICertificationRunner
{
    VendorVerdict Run(CertificationContext context);
}

public sealed class CertificationProvider(IEnumerable<ICertificationRule>? rules = null) : ICertificationProvider
{
    private readonly IReadOnlyList<ICertificationRule> _rules = rules?.ToList() ?? [];

    public IReadOnlyList<ICertificationRule> RulesFor(VendorType vendor) => _rules;

    /// <summary>The rules every lab run applies: today the profile-evidence rule, which keeps a FieldVerified profile honest.</summary>
    public static CertificationProvider Default { get; } = new([new ProfileEvidenceRule()]);
}

public sealed class CertificationRunner(ICertificationProvider? provider = null) : ICertificationRunner
{
    private readonly ICertificationProvider _provider = provider ?? new CertificationProvider();

    public VendorVerdict Run(CertificationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var issues = context.VendorDir is null ? [] : Evidence.Verify(context.VendorDir, context.Results);
        var verdict = Evaluator.Evaluate(context.Vendor, context.Cases, context.Results, context.Pilot, context.Criteria, issues);
        var findings = _provider.RulesFor(context.Vendor).SelectMany(r => r.Evaluate(context)).ToList();
        if (findings.Count == 0)
        {
            return verdict;
        }

        var blockers = verdict.Blockers.Concat(findings.Where(f => f.Kind == FindingKind.Blocker).Select(f => $"{f.RuleId}: {f.Message}")).ToList();
        var conditions = verdict.Conditions.Concat(findings.Where(f => f.Kind == FindingKind.Condition).Select(f => $"{f.RuleId}: {f.Message}")).ToList();
        var dataIssues = verdict.DataIssues.Concat(findings.Where(f => f.Kind == FindingKind.DataIssue).Select(f => $"{f.RuleId}: {f.Message}")).ToList();
        if (findings.Any(f => f.Kind == FindingKind.DataIssue) && verdict.DataIssues.Count == 0)
        {
            blockers.Add($"{dataIssues.Count} data or evidence issue(s); see the issue list.");
        }

        var final = blockers.Count > 0 ? Verdict.NotCertified : conditions.Count > 0 ? Verdict.Conditional : Verdict.Certified;
        return verdict with { Verdict = final, Blockers = blockers, Conditions = conditions, DataIssues = dataIssues };
    }
}

/// <summary>
/// A vendor profile may say it was verified on real hardware only if the vendor's lab folder holds captures. Part of <see cref="CertificationProvider.Default"/>.
/// </summary>
public sealed class ProfileEvidenceRule : ICertificationRule
{
    private static readonly string[] CaptureFolders = ["Environment", "Registry", "StatusCaptures", "EventCaptures"];

    public string Id => "PROFILE-EVIDENCE";

    public string Description => "A profile marked FieldVerified needs captures in the vendor's lab folder.";

    public IEnumerable<CertificationFinding> Evaluate(CertificationContext context)
    {
        var profile = XfsVendorProfiles.ByVendor(context.Vendor);
        if (!profile.FieldVerified || context.VendorDir is null)
        {
            yield break;
        }

        var any = CaptureFolders.Any(f =>
            Directory.Exists(Path.Combine(context.VendorDir, f)) &&
            Directory.EnumerateFiles(Path.Combine(context.VendorDir, f)).Any(file => Path.GetFileName(file) != ".gitkeep"));
        if (!any)
        {
            yield return new CertificationFinding(Id, FindingKind.Blocker,
                $"Profile {profile.Id} is marked FieldVerified but {string.Join(", ", CaptureFolders)} hold no captures. Commit the Explorer export or clear the flag.");
        }
    }
}
