namespace Atm360.Analytics;

public enum RecurrenceTrend
{
    Steady,
    Accelerating,
    Slowing,
}

public sealed record RecurringFault(string Key, string Type, string? Device, int Count, DateTimeOffset FirstAt, DateTimeOffset LastAt, double MedianGapHours, double MeanRepairMinutes, RecurrenceTrend Trend);

public enum RiskBand
{
    Low,
    Medium,
    High,
    Critical,
}

public sealed record FailureRisk(int Score, RiskBand Band, IReadOnlyList<string> Reasons);

/// <summary>Recurring faults and a transparent failure-risk indicator. The risk is a rule-based score, not a statistical model: every point comes with its reason.</summary>
public static class FaultAnalysis
{
    public static IReadOnlyList<RecurringFault> Recurring(IEnumerable<Fault> faults, DateTimeOffset now, AnalyticsOptions o)
    {
        var since = now - TimeSpan.FromDays(o.RecurringWindowDays);
        var result = new List<RecurringFault>();
        foreach (var g in faults.Where(f => f.Start >= since).GroupBy(f => (f.Type, f.DeviceKey)))
        {
            var starts = g.Select(f => f.Start).Order().ToList();
            if (starts.Count < o.RecurringMinCount)
            {
                continue;
            }

            var gaps = starts.Zip(starts.Skip(1), (a, b) => (b - a).TotalHours).ToList();
            var half = gaps.Count / 2;
            var trend = RecurrenceTrend.Steady;
            if (gaps.Count >= 3)
            {
                var early = gaps.Take(half).Average();
                var late = gaps.Skip(gaps.Count - half).Average();
                trend = late < early * 0.75 ? RecurrenceTrend.Accelerating : late > early * 1.33 ? RecurrenceTrend.Slowing : RecurrenceTrend.Steady;
            }

            var done = g.Where(f => f.End is not null).Select(f => (f.End!.Value - f.Start).TotalMinutes).ToList();
            result.Add(new RecurringFault($"{g.Key.Type}|{g.Key.DeviceKey}", g.Key.Type, g.Key.DeviceKey, starts.Count, starts[0], starts[^1], Math.Round(PaperForecaster.Median(gaps), 1), done.Count > 0 ? Math.Round(done.Average(), 1) : 0, trend));
        }

        return [.. result.OrderByDescending(r => r.Trend == RecurrenceTrend.Accelerating).ThenByDescending(r => r.Count).ThenBy(r => r.Key, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Score 0 to 100 from the faults of one ATM (or one device). Points: failures in the last 7 days (15, 30, 45); a rate at least twice (+15) or
    /// 1.5 times (+8) the previous 23 days; the same fault three times in 30 days (+20); a Critical fault in the last 7 days (+10); a failure still open (+10).
    /// Bands: below 25 Low, below 50 Medium, below 75 High, otherwise Critical.
    /// </summary>
    public static FailureRisk Risk(IReadOnlyCollection<Fault> faults, DateTimeOffset now, AnalyticsOptions o)
    {
        var failures = faults.Where(f => f.Severity >= o.FailureMinSeverity).ToList();
        var week = now - TimeSpan.FromDays(7);
        var prior = now - TimeSpan.FromDays(30);
        var last7 = failures.Where(f => f.Start >= week).ToList();
        var earlier = failures.Where(f => f.Start >= prior && f.Start < week).ToList();
        var score = 0;
        var why = new List<string>();
        if (last7.Count > 0)
        {
            var p = Math.Min(45, 15 * last7.Count);
            score += p;
            why.Add($"{last7.Count} failure(s) in the last 7 days (+{p}).");
        }

        var priorPerWeek = earlier.Count / (23.0 / 7);
        if (earlier.Count > 0 && last7.Count >= 2 * priorPerWeek)
        {
            score += 15;
            why.Add($"The failure rate is at least twice the previous 23 days ({last7.Count} against {priorPerWeek:0.#} per week) (+15).");
        }
        else if (earlier.Count > 0 && last7.Count >= 1.5 * priorPerWeek && last7.Count > priorPerWeek)
        {
            score += 8;
            why.Add($"The failure rate is above the previous 23 days ({last7.Count} against {priorPerWeek:0.#} per week) (+8).");
        }

        var worst = failures.Where(f => f.Start >= prior).GroupBy(f => (f.Type, f.DeviceKey)).Select(g => (g.Key.Type, Count: g.Count())).OrderByDescending(x => x.Count).FirstOrDefault();
        if (worst.Count >= o.RecurringMinCount)
        {
            score += 20;
            why.Add($"{worst.Type} happened {worst.Count} times in 30 days (+20).");
        }

        if (last7.Any(f => f.Severity >= 5))
        {
            score += 10;
            why.Add("A Critical fault occurred in the last 7 days (+10).");
        }

        if (failures.Any(f => f.End is null))
        {
            score += 10;
            why.Add("A failure is still open (+10).");
        }

        score = Math.Min(100, score);
        return new FailureRisk(score, score < 25 ? RiskBand.Low : score < 50 ? RiskBand.Medium : score < 75 ? RiskBand.High : RiskBand.Critical, why);
    }
}
