using System.Text.RegularExpressions;
using Atm360.RemoteOperations;

namespace Atm360.OperationsAnalytics;

/// <summary>An alert, reduced to what the calculations need.</summary>
public sealed record IncidentSample(string TerminalId, string AlertType, DateTimeOffset StartedUtc, DateTimeOffset? ResolvedUtc);

public enum HealingStep
{
    Detected,
    ActionStarted,
    ActionSucceeded,
    ActionFailed,
    Deferred,
    Escalated,
    Recovered,
}

/// <summary>One self-healing journal event: the scenario name and what happened. Parsed from the agent's text by <see cref="HealingParser"/>.</summary>
public sealed record HealingSample(string TerminalId, string Scenario, HealingStep Step, string Detail, DateTimeOffset AtUtc);

/// <summary>An agent start that followed an unclean shutdown.</summary>
public sealed record AgentCrashSample(string TerminalId, DateTimeOffset AtUtc);

public sealed record CountItem(string Key, int Count);

public sealed record RateResult(int Successes, int Total, double? Percent)
{
    public static RateResult Of(int ok, int total) => new(ok, total, total == 0 ? null : Math.Round(100.0 * ok / total, 1));
}

public sealed record DurationResult(int Samples, double? MeanMinutes, double? MedianMinutes);

public sealed record AgentStability(int AtmsWithCrashes, int TotalCrashes, double CrashesPerAtmPer30Days, IReadOnlyList<CountItem> Worst);

public sealed record ReliabilityByType(string AlertType, int Incidents, DurationResult Mttr, double? MtbfHours);

public sealed record WorkloadItem(string Person, int Requested, int Completed, int Failed, int Approvals, double? MedianApprovalMinutes);

public sealed record HealingSummary(int Episodes, int Healed, int SelfCleared, int Escalated, int RecoveredAfterEscalation, double? SuccessPercent);

public sealed record OperationsAnalyticsReport(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyList<CountItem> MostRestartedAtms,
    IReadOnlyList<CountItem> MostFrequentFailures,
    AgentStability AgentStability,
    DurationResult Mttr,
    double? MtbfHours,
    IReadOnlyList<ReliabilityByType> ByType,
    RateResult CommandSuccess,
    RateResult RecoveryRate,
    HealingSummary AutoHeal,
    IReadOnlyList<WorkloadItem> Workload,
    IReadOnlyList<string> Notes);

public sealed record AnalyticsInput(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyList<CommandRecord> Commands,
    IReadOnlyList<IncidentSample> Incidents,
    IReadOnlyList<HealingSample> Healing,
    IReadOnlyList<AgentCrashSample> Crashes,
    int Top = 10);

/// <summary>
/// Operational analytics, with every definition written next to the code that computes it. All inputs are filtered to the window first. Nothing here reads a database or the clock, so a
/// report is repeatable from the same input.
/// </summary>
public static class OperationsAnalyticsCalculator
{
    private static readonly HashSet<string> RestartTypes = new(StringComparer.Ordinal) { "services.restart", "apps.restart", "middleware.restart", "atmapp.restart" };

    public static OperationsAnalyticsReport Compute(AnalyticsInput x)
    {
        var from = x.FromUtc;
        var to = x.ToUtc;
        var top = Math.Clamp(x.Top, 1, 100);
        var commands = x.Commands.Where(c => c.CreatedUtc >= from && c.CreatedUtc < to).ToList();
        var incidents = x.Incidents.Where(i => i.StartedUtc >= from && i.StartedUtc < to).ToList();
        var healing = x.Healing.Where(h => h.AtUtc >= from && h.AtUtc < to).OrderBy(h => h.AtUtc).ToList();
        var crashes = x.Crashes.Where(c => c.AtUtc >= from && c.AtUtc < to).ToList();
        var notes = new List<string>();
        if (commands.Count == 0 && incidents.Count == 0 && healing.Count == 0)
        {
            notes.Add("There is no data in this window.");
        }

        return new OperationsAnalyticsReport(
            from, to,
            MostRestarted(commands, healing, top),
            [.. incidents.GroupBy(i => i.AlertType).Select(g => new CountItem(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Key, StringComparer.Ordinal).Take(top)],
            Stability(crashes, from, to, top),
            Mttr(incidents),
            Mtbf(incidents),
            [.. incidents.GroupBy(i => i.AlertType).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new ReliabilityByType(g.Key, g.Count(), Mttr(g.ToList()), Mtbf(g.ToList())))],
            CommandSuccess(commands),
            Recovery(incidents),
            Heal(healing),
            Workload(commands, top),
            notes);
    }

    /// <summary>Restarts per ATM: completed restart commands plus automatic restarts the agent started (self-healing steps that ran a restart action).</summary>
    internal static IReadOnlyList<CountItem> MostRestarted(IReadOnlyList<CommandRecord> commands, IReadOnlyList<HealingSample> healing, int top)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in commands.Where(c => RestartTypes.Contains(c.Type) && c.State == CommandState.Completed))
        {
            counts[c.TerminalId] = counts.GetValueOrDefault(c.TerminalId) + 1;
        }

        foreach (var h in healing.Where(h => h.Step == HealingStep.ActionStarted && h.Detail.Contains("restart", StringComparison.OrdinalIgnoreCase)))
        {
            counts[h.TerminalId] = counts.GetValueOrDefault(h.TerminalId) + 1;
        }

        return [.. counts.Select(p => new CountItem(p.Key, p.Value)).OrderByDescending(c => c.Count).ThenBy(c => c.Key, StringComparer.Ordinal).Take(top)];
    }

    /// <summary>Agent stability: starts that followed an unclean shutdown (a crash, power loss or kill). Rate is crashes per ATM that reported at least one, scaled to 30 days; ATMs with no crash are not in the denominator because the input has no list of healthy ATMs.</summary>
    internal static AgentStability Stability(IReadOnlyList<AgentCrashSample> crashes, DateTimeOffset from, DateTimeOffset to, int top)
    {
        var byAtm = crashes.GroupBy(c => c.TerminalId).Select(g => new CountItem(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
        var days = Math.Max(1.0, (to - from).TotalDays);
        var rate = byAtm.Count == 0 ? 0 : Math.Round(crashes.Count / (double)byAtm.Count * 30.0 / days, 2);
        return new AgentStability(byAtm.Count, crashes.Count, rate, [.. byAtm.Take(top)]);
    }

    /// <summary>MTTR: mean and median minutes from an incident starting to it resolving, over incidents that have resolved. Unresolved incidents are not counted (they would make the number look better than it is, so the recovery rate reports them).</summary>
    internal static DurationResult Mttr(IReadOnlyList<IncidentSample> incidents)
    {
        var minutes = incidents.Where(i => i.ResolvedUtc is not null && i.ResolvedUtc >= i.StartedUtc).Select(i => (i.ResolvedUtc!.Value - i.StartedUtc).TotalMinutes).Order().ToList();
        return minutes.Count == 0 ? new DurationResult(0, null, null) : new DurationResult(minutes.Count, Math.Round(minutes.Average(), 1), Math.Round(Median(minutes), 1));
    }

    /// <summary>MTBF: for one ATM and alert type, the time from one incident resolving to the next starting; the mean of those gaps in hours. Needs at least two incidents on the same ATM and type, and the earlier one resolved.</summary>
    internal static double? Mtbf(IReadOnlyList<IncidentSample> incidents)
    {
        var gaps = new List<double>();
        foreach (var g in incidents.GroupBy(i => (i.TerminalId, i.AlertType)))
        {
            var ordered = g.OrderBy(i => i.StartedUtc).ToList();
            for (var n = 1; n < ordered.Count; n++)
            {
                if (ordered[n - 1].ResolvedUtc is { } r && ordered[n].StartedUtc >= r)
                {
                    gaps.Add((ordered[n].StartedUtc - r).TotalHours);
                }
            }
        }

        return gaps.Count == 0 ? null : Math.Round(gaps.Average(), 1);
    }

    /// <summary>Command success rate: Completed over Completed, Failed and TimedOut. Pending, accepted, executing and canceled commands are not outcomes yet or were withdrawn, so they are left out.</summary>
    internal static RateResult CommandSuccess(IReadOnlyList<CommandRecord> commands)
    {
        var done = commands.Where(c => c.State is CommandState.Completed or CommandState.Failed or CommandState.TimedOut).ToList();
        return RateResult.Of(done.Count(c => c.State == CommandState.Completed), done.Count);
    }

    /// <summary>Recovery rate: the share of incidents started in the window that have resolved by the end of it.</summary>
    internal static RateResult Recovery(IReadOnlyList<IncidentSample> incidents) => RateResult.Of(incidents.Count(i => i.ResolvedUtc is not null), incidents.Count);

    /// <summary>
    /// Auto-heal: per ATM and scenario, read the events in order. An action started after detection and followed by Recovered counts as healed; Recovered with no action is self-cleared;
    /// Escalated is escalated, and a later Recovered is counted as recovered after escalation, not as healed. Success is healed over healed plus escalated.
    /// </summary>
    internal static HealingSummary Heal(IReadOnlyList<HealingSample> healing)
    {
        int healed = 0, selfCleared = 0, escalated = 0, afterEscalation = 0, episodes = 0;
        foreach (var g in healing.GroupBy(h => (h.TerminalId, h.Scenario)))
        {
            var acted = false;
            var wasEscalated = false;
            var open = false;
            foreach (var h in g.OrderBy(h => h.AtUtc))
            {
                switch (h.Step)
                {
                    case HealingStep.Detected:
                        if (!open)
                        {
                            episodes++;
                        }

                        open = true;
                        acted = false;
                        wasEscalated = false;
                        break;
                    case HealingStep.ActionStarted:
                        acted = true;
                        break;
                    case HealingStep.Escalated:
                        if (!wasEscalated)
                        {
                            escalated++;
                        }

                        wasEscalated = true;
                        break;
                    case HealingStep.Recovered:
                        if (wasEscalated)
                        {
                            afterEscalation++;
                        }
                        else if (acted)
                        {
                            healed++;
                        }
                        else
                        {
                            selfCleared++;
                        }

                        open = false;
                        acted = false;
                        wasEscalated = false;
                        break;
                }
            }
        }

        var denom = healed + escalated;
        return new HealingSummary(episodes, healed, selfCleared, escalated, afterEscalation, denom == 0 ? null : Math.Round(100.0 * healed / denom, 1));
    }

    /// <summary>
    /// Workload per person: commands requested, how many completed or failed, approvals given, and the median minutes from a command being requested to their approval. This is for balancing
    /// work and spotting bottlenecks in approval. It counts activity, not quality, and is not a performance score.
    /// </summary>
    internal static IReadOnlyList<WorkloadItem> Workload(IReadOnlyList<CommandRecord> commands, int top)
    {
        var people = new Dictionary<string, (int Req, int Done, int Failed, int Appr, List<double> Latency)>(StringComparer.Ordinal);
        (int, int, int, int, List<double>) Get(string p) => people.TryGetValue(p, out var v) ? v : (0, 0, 0, 0, []);
        foreach (var c in commands)
        {
            var (r, d, f, a, l) = Get(c.RequestedBy);
            people[c.RequestedBy] = (r + 1, d + (c.State == CommandState.Completed ? 1 : 0), f + (c.State is CommandState.Failed or CommandState.TimedOut ? 1 : 0), a, l);
            foreach (var ap in c.Approvals)
            {
                var (r2, d2, f2, a2, l2) = Get(ap.Approver);
                l2.Add(Math.Max(0, (ap.AtUtc - c.CreatedUtc).TotalMinutes));
                people[ap.Approver] = (r2, d2, f2, a2 + 1, l2);
            }
        }

        return [.. people.Select(p => new WorkloadItem(p.Key, p.Value.Req, p.Value.Done, p.Value.Failed, p.Value.Appr, p.Value.Latency.Count == 0 ? null : Math.Round(Median([.. p.Value.Latency.Order()]), 1)))
            .OrderByDescending(w => w.Requested + w.Approvals).ThenBy(w => w.Person, StringComparer.Ordinal).Take(top)];
    }

    private static double Median(IReadOnlyList<double> sorted)
    {
        var n = sorted.Count;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[(n / 2) - 1] + sorted[n / 2]) / 2.0;
    }
}

/// <summary>Reads the text the agent writes for each self-healing step: "{scenario} {step}: {detail}".</summary>
public static partial class HealingParser
{
    [GeneratedRegex(@"(?<![A-Za-z0-9_.\-])(?<scenario>[A-Za-z0-9_.\-]{1,100}) (?<step>Detected|ActionStarted|ActionSucceeded|ActionFailed|Deferred|Escalated|Recovered): ?(?<detail>[^""\\]{0,300})", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static HealingSample? TryParse(string terminalId, string attributesText, DateTimeOffset at)
    {
        var m = Pattern().Match(attributesText);
        return m.Success && Enum.TryParse<HealingStep>(m.Groups["step"].Value, out var step) ? new HealingSample(terminalId, m.Groups["scenario"].Value, step, m.Groups["detail"].Value, at) : null;
    }
}
