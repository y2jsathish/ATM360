using Atm360.Devices;

namespace Atm360.VendorCertification.Tests;

public class RuleTests
{
    private sealed class Rule(FindingKind kind) : ICertificationRule
    {
        public string Id => "T-1";

        public string Description => "test";

        public IEnumerable<CertificationFinding> Evaluate(CertificationContext context) => [new CertificationFinding(Id, kind, "x")];
    }

    private static CertificationContext Context(string? dir = null, VendorType v = VendorType.NCR) =>
        new(v, Catalog.For(v), Lab.Template(v), null, new AcceptanceCriteria(), dir);

    [Fact]
    public void Without_rules_the_runner_returns_the_evaluator_verdict_unchanged()
    {
        var ctx = Context();

        var run = new CertificationRunner().Run(ctx);
        var direct = Evaluator.Evaluate(ctx.Vendor, ctx.Cases, ctx.Results, ctx.Pilot, ctx.Criteria);

        Assert.Equal(direct.Verdict, run.Verdict);
        Assert.Equal(direct.Blockers, run.Blockers);
    }

    [Fact]
    public void A_blocker_finding_adds_a_blocker_and_a_condition_finding_adds_a_condition()
    {
        var blocked = new CertificationRunner(new CertificationProvider([new Rule(FindingKind.Blocker)])).Run(Context());
        var conditional = new CertificationRunner(new CertificationProvider([new Rule(FindingKind.Condition)])).Run(Context());

        Assert.Contains("T-1: x", blocked.Blockers);
        Assert.Contains("T-1: x", conditional.Conditions);
        Assert.Equal(Verdict.NotCertified, blocked.Verdict);
    }

    [Fact]
    public void A_data_issue_finding_is_listed_with_the_data_issues_and_blocks()
    {
        var run = new CertificationRunner(new CertificationProvider([new Rule(FindingKind.DataIssue)])).Run(Context());

        Assert.Contains("T-1: x", run.DataIssues);
        Assert.Equal(Verdict.NotCertified, run.Verdict);
    }

    [Fact]
    public void The_profile_evidence_rule_flags_a_field_verified_profile_with_an_empty_lab_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ATM360-rule-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Directory.CreateDirectory(Path.Combine(dir, "StatusCaptures"));
            File.WriteAllText(Path.Combine(dir, "StatusCaptures", ".gitkeep"), string.Empty);
            var rule = new ProfileEvidenceRule();

            Assert.Single(rule.Evaluate(Context(dir, VendorType.DieboldNixdorf)));      // DN profile is field verified, folder empty

            File.WriteAllText(Path.Combine(dir, "StatusCaptures", "export-153143.json"), "{}");
            Assert.Empty(rule.Evaluate(Context(dir, VendorType.DieboldNixdorf)));
            Assert.Empty(rule.Evaluate(Context(dir, VendorType.NCR)));                  // not marked verified: nothing to prove
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
