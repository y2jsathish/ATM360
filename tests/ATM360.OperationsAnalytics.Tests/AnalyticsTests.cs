using Atm360.OperationsAnalytics;
using Atm360.RemoteOperations;

namespace Atm360.OperationsAnalytics.Tests;

public class AnalyticsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = T0.AddDays(30);

    private static CommandRecord Cmd(string type, string term, CommandState state, string by = "alice", int day = 1, params (string Who, int Minutes)[] approvals) => new()
    {
        Id = Guid.NewGuid(),
        CorrelationId = Guid.NewGuid(),
        RequestedBy = by,
        IdempotencyKey = Guid.NewGuid().ToString(),
        RequestHash = "h",
        AtmId = 1,
        TerminalId = term,
        Region = "R",
        Vendor = VendorFamily.Unknown,
        Type = type,
        Level = RiskLevel.Level2,
        Parameters = new Dictionary<string, string>(),
        Reason = "r",
        CreatedUtc = T0.AddDays(day),
        ExpiresUtc = T0.AddDays(day + 1),
        State = state,
        Approvals = [.. approvals.Select(a => new Approval(a.Who, T0.AddDays(day).AddMinutes(a.Minutes), null))],
    };

    private static IncidentSample Inc(string term, string type, double startHours, double? resolveHours) =>
        new(term, type, T0.AddHours(startHours), resolveHours is null ? null : T0.AddHours(resolveHours.Value));

    private static AnalyticsInput Input(IEnumerable<CommandRecord>? c = null, IEnumerable<IncidentSample>? i = null, IEnumerable<HealingSample>? h = null, IEnumerable<AgentCrashSample>? k = null) =>
        new(T0, End, [.. c ?? []], [.. i ?? []], [.. h ?? []], [.. k ?? []]);

    [Fact]
    public void Empty_input_gives_a_report_that_says_so_and_no_divisions_by_zero()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input());
        Assert.Contains("no data", r.Notes[0]);
        Assert.Null(r.CommandSuccess.Percent);
        Assert.Null(r.Mttr.MeanMinutes);
        Assert.Null(r.MtbfHours);
        Assert.Null(r.AutoHeal.SuccessPercent);
        Assert.Equal(0, r.AgentStability.CrashesPerAtmPer30Days);
    }

    [Fact]
    public void Most_restarted_counts_completed_restart_commands_and_automatic_restarts_only()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(
            c:
            [
                Cmd("services.restart", "A", CommandState.Completed), Cmd("services.restart", "A", CommandState.Completed), Cmd("apps.restart", "B", CommandState.Completed),
                Cmd("services.restart", "B", CommandState.Failed), Cmd("logs.collect", "B", CommandState.Completed), Cmd("services.restart", "C", CommandState.Pending),
            ],
            h: [new HealingSample("B", "S", HealingStep.ActionStarted, "services.restart:Atm360Worker", T0.AddDays(2)), new HealingSample("B", "S", HealingStep.ActionStarted, "cleanup:own-files", T0.AddDays(2))]));
        Assert.Equal([("A", 2), ("B", 2)], r.MostRestartedAtms.Select(x => (x.Key, x.Count)));
    }

    [Fact]
    public void Failures_are_counted_by_alert_type_most_first_with_a_stable_tie_break()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(i: [Inc("A", "NetworkDown", 1, 2), Inc("B", "DiskLow", 1, 2), Inc("C", "DiskLow", 3, 4), Inc("D", "CpuHigh", 1, 2)]));
        Assert.Equal(["DiskLow", "CpuHigh", "NetworkDown"], r.MostFrequentFailures.Select(x => x.Key));
    }

    [Fact]
    public void Mttr_uses_resolved_incidents_only_and_reports_mean_and_median()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(i: [Inc("A", "X", 0, 1), Inc("B", "X", 0, 2), Inc("C", "X", 0, 6), Inc("D", "X", 0, null)]));
        Assert.Equal(3, r.Mttr.Samples);
        Assert.Equal(180, r.Mttr.MeanMinutes);
        Assert.Equal(120, r.Mttr.MedianMinutes);
        Assert.Equal(75.0, r.RecoveryRate.Percent);
    }

    [Fact]
    public void Mtbf_is_resolve_to_next_start_per_atm_and_type()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(i:
        [
            Inc("A", "X", 0, 1), Inc("A", "X", 11, 12), Inc("A", "X", 36, 37),   // gaps 10 h and 24 h
            Inc("B", "X", 0, 1),                                                  // single: no gap
            Inc("A", "Y", 0, null), Inc("A", "Y", 5, 6),                          // first unresolved: no gap
        ]));
        Assert.Equal(17.0, r.MtbfHours);
        Assert.Null(r.ByType.Single(t => t.AlertType == "Y").MtbfHours);
        Assert.Equal(17.0, r.ByType.Single(t => t.AlertType == "X").MtbfHours);
    }

    [Fact]
    public void Command_success_rate_ignores_commands_that_have_no_outcome_yet()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(c:
        [
            Cmd("x", "A", CommandState.Completed), Cmd("x", "A", CommandState.Completed), Cmd("x", "A", CommandState.Completed), Cmd("x", "A", CommandState.Failed),
            Cmd("x", "A", CommandState.TimedOut), Cmd("x", "A", CommandState.Pending), Cmd("x", "A", CommandState.Canceled), Cmd("x", "A", CommandState.Executing),
        ]));
        Assert.Equal(new RateResult(3, 5, 60.0), r.CommandSuccess);
    }

    [Fact]
    public void Window_is_applied_to_every_input()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(
            c: [Cmd("services.restart", "A", CommandState.Completed, day: 40)],
            i: [new IncidentSample("A", "X", T0.AddDays(-1), T0.AddHours(1))],
            k: [new AgentCrashSample("A", T0.AddDays(31))]));
        Assert.Empty(r.MostRestartedAtms);
        Assert.Empty(r.MostFrequentFailures);
        Assert.Equal(0, r.AgentStability.TotalCrashes);
    }

    [Fact]
    public void Agent_stability_counts_crashes_per_atm_scaled_to_thirty_days()
    {
        var crashes = new[] { "A", "A", "A", "B" }.Select((t, n) => new AgentCrashSample(t, T0.AddDays(n + 1))).ToList();
        var r = OperationsAnalyticsCalculator.Compute(new AnalyticsInput(T0, T0.AddDays(60), [], [], [], crashes));
        Assert.Equal(2, r.AgentStability.AtmsWithCrashes);
        Assert.Equal(4, r.AgentStability.TotalCrashes);
        Assert.Equal(1.0, r.AgentStability.CrashesPerAtmPer30Days);   // 4 crashes / 2 ATMs over 60 days = 1 per 30
        Assert.Equal("A", r.AgentStability.Worst[0].Key);
    }

    private static HealingSample H(HealingStep s, double hours, string term = "A", string scn = "ServiceStopped.Atm360Worker") => new(term, scn, s, s.ToString(), T0.AddHours(hours));

    [Fact]
    public void Auto_heal_separates_healed_self_cleared_escalated_and_recovered_after_escalation()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(h:
        [
            // healed
            H(HealingStep.Detected, 1), H(HealingStep.ActionStarted, 2), H(HealingStep.ActionSucceeded, 2), H(HealingStep.Recovered, 3),
            // cleared by itself, no action
            H(HealingStep.Detected, 10), H(HealingStep.Recovered, 11),
            // escalated, then a person fixed it
            H(HealingStep.Detected, 20), H(HealingStep.ActionStarted, 21), H(HealingStep.ActionFailed, 21), H(HealingStep.Escalated, 22), H(HealingStep.Recovered, 30),
            // escalated and still open
            H(HealingStep.Detected, 40, "B"), H(HealingStep.Escalated, 41, "B"),
        ]));
        var a = r.AutoHeal;
        Assert.Equal(4, a.Episodes);
        Assert.Equal(1, a.Healed);
        Assert.Equal(1, a.SelfCleared);
        Assert.Equal(2, a.Escalated);
        Assert.Equal(1, a.RecoveredAfterEscalation);
        Assert.Equal(33.3, a.SuccessPercent);
    }

    [Fact]
    public void Workload_counts_requests_approvals_and_median_approval_time()
    {
        var r = OperationsAnalyticsCalculator.Compute(Input(c:
        [
            Cmd("services.restart", "A", CommandState.Completed, "alice", 1, ("bob", 10)),
            Cmd("services.restart", "B", CommandState.Failed, "alice", 2, ("bob", 30), ("carol", 5)),
            Cmd("logs.collect", "C", CommandState.Completed, "bob", 3),
        ]));
        var bob = r.Workload.Single(w => w.Person == "bob");
        Assert.Equal((1, 1, 0, 2, 20.0), (bob.Requested, bob.Completed, bob.Failed, bob.Approvals, bob.MedianApprovalMinutes));
        var alice = r.Workload.Single(w => w.Person == "alice");
        Assert.Equal((2, 1, 1, 0), (alice.Requested, alice.Completed, alice.Failed, alice.Approvals));
        Assert.Null(alice.MedianApprovalMinutes);
    }

    [Fact]
    public void Top_is_clamped()
    {
        var many = Enumerable.Range(0, 30).Select(n => Cmd("services.restart", "T" + n, CommandState.Completed)).ToList();
        Assert.Equal(5, OperationsAnalyticsCalculator.Compute(new AnalyticsInput(T0, End, many, [], [], [], 5)).MostRestartedAtms.Count);
        Assert.Equal(30, OperationsAnalyticsCalculator.Compute(new AnalyticsInput(T0, End, many, [], [], [], 1000)).MostRestartedAtms.Count);
    }

    [Theory]
    [InlineData("[{\"name\":\"condition\",\"value\":\"SelfHealingAction\"},{\"name\":\"detail\",\"value\":\"ServiceStopped.Atm360Worker ActionStarted: services.restart:Atm360Worker\"}]", "ServiceStopped.Atm360Worker", HealingStep.ActionStarted)]
    [InlineData("{\"detail\":\"MemoryHigh Escalated: Site policy does not allow an automatic action. The agent uses 1800 MB.\"}", "MemoryHigh", HealingStep.Escalated)]
    [InlineData("{\"detail\":\"DiskLow Recovered: Verified.\"}", "DiskLow", HealingStep.Recovered)]
    public void Healing_text_is_parsed(string text, string scenario, HealingStep step)
    {
        var s = HealingParser.TryParse("A", text, T0)!;
        Assert.Equal((scenario, step), (s.Scenario, s.Step));
    }

    [Fact]
    public void Text_that_is_not_a_healing_step_is_ignored() => Assert.Null(HealingParser.TryParse("A", "{\"detail\":\"CPU at 99%\"}", T0));
}
