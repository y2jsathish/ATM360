namespace Atm360.Analytics;

/// <summary>One recorded cash level (core.CashLevelHistory).</summary>
public sealed record LevelSample(DateTimeOffset At, int Count, bool Replenished);

public enum ForecastStatus
{
    /// <summary>Too little history in the current cycle. No date is offered.</summary>
    InsufficientData,

    /// <summary>History exists but the count is not going down.</summary>
    NotDepleting,

    AlreadyLow,

    AlreadyEmpty,

    Forecast,

    /// <summary>Depleting, but not within the horizon.</summary>
    BeyondHorizon,
}

public sealed record CashForecast(
    ForecastStatus Status,
    Confidence Confidence,
    int CurrentCount,
    int LowThreshold,
    double? NotesPerHour,
    DateTimeOffset? LowAt,
    DateTimeOffset? EmptyAt,
    DateTimeOffset? EarliestEmptyAt,
    DateTimeOffset? LatestEmptyAt,
    int SamplesUsed,
    bool WeekdayPatternApplied,
    string Basis);

/// <summary>
/// When a cassette will reach its low threshold and run out, from its recorded levels. The method is deliberately plain so an operator can check
/// it: the withdrawal rate is the notes taken per hour over the last days (replenishments excluded), shaped by the day-of-week pattern when there is
/// enough history, then projected hour by hour. A range comes from how much the daily withdrawals vary. It says "insufficient data" instead of guessing.
/// </summary>
public static class CashForecaster
{
    public static CashForecast Forecast(IReadOnlyList<LevelSample> samples, int capacity, int lowThreshold, DateTimeOffset now, AnalyticsOptions o)
    {
        var s = samples.OrderBy(x => x.At).ToList();
        if (s.Count == 0)
        {
            return Insufficient(0, lowThreshold, 0, "No cash levels have been recorded for this cassette.");
        }

        var last = s[^1];
        var current = last.Count;
        if (current <= 0)
        {
            return new CashForecast(ForecastStatus.AlreadyEmpty, Confidence.High, current, lowThreshold, null, null, last.At, null, null, s.Count, false, "The cassette is empty.");
        }

        if (current <= lowThreshold)
        {
            return new CashForecast(ForecastStatus.AlreadyLow, Confidence.High, current, lowThreshold, null, last.At, null, null, null, s.Count, false, "The cassette is at or below its low threshold.");
        }

        var intervals = Intervals(s, capacity, o);
        var cutoff = last.At - TimeSpan.FromDays(o.RateLookbackDays);
        var recent = intervals.Where(i => i.End > cutoff).ToList();
        var hours = recent.Sum(i => i.Hours);
        var samplesUsed = recent.Count + (recent.Count > 0 ? 1 : 0);
        if (recent.Count + 1 < o.MinSamples || TimeSpan.FromHours(hours) < o.MinSpan)
        {
            return Insufficient(current, lowThreshold, samplesUsed, $"Only {samplesUsed} samples over {hours:0.#} hours since the last replenishment; at least {o.MinSamples} samples over {o.MinSpan.TotalHours:0.#} hours are needed.");
        }

        var consumed = recent.Sum(i => i.Consumed);
        if (consumed <= 0)
        {
            return new CashForecast(ForecastStatus.NotDepleting, Confidence.Medium, current, lowThreshold, 0, null, null, null, null, samplesUsed, false, $"No notes were taken over the last {hours:0.#} hours.");
        }

        var rate = consumed / hours;
        var (profile, applied) = WeekdayProfile(intervals, o);
        var (hi, lo, spread) = DailySpread(recent);

        DateTimeOffset? Project(int target, double scale)
        {
            var left = (double)current - target;
            var t = last.At;
            var end = now + TimeSpan.FromDays(o.HorizonDays);
            if (t < now - TimeSpan.FromDays(1))
            {
                t = now;   // the latest sample is stale; continue from now with the same count (a stale cassette is flagged by the caller)
            }

            while (t < end)
            {
                left -= rate * scale * profile[(int)t.UtcDateTime.DayOfWeek];
                t = t.AddHours(1);
                if (left <= 0)
                {
                    return t;
                }
            }

            return null;
        }

        var lowAt = Project(lowThreshold, 1);
        var emptyAt = Project(0, 1);
        var earliest = spread ? Project(0, hi) : null;
        var latest = spread ? Project(0, lo) : null;
        var confidence = Rate(recent, hours, applied, spread);
        var basis = $"{consumed:0} notes taken over {hours:0.#} hours ({rate:0.##} per hour){(applied ? ", shaped by the day-of-week pattern" : ", flat (not enough history for a weekly pattern)")}.";
        if (lowAt is null)
        {
            return new CashForecast(ForecastStatus.BeyondHorizon, confidence, current, lowThreshold, rate, null, null, null, null, samplesUsed, applied, basis + $" The low threshold is not reached within {o.HorizonDays} days.");
        }

        return new CashForecast(ForecastStatus.Forecast, confidence, current, lowThreshold, rate, lowAt, emptyAt, earliest, latest, samplesUsed, applied, basis);
    }

    private static CashForecast Insufficient(int current, int low, int used, string why) =>
        new(ForecastStatus.InsufficientData, Confidence.None, current, low, null, null, null, null, null, used, false, why);

    private sealed record Interval(DateTimeOffset Start, DateTimeOffset End, double Hours, double Consumed);

    /// <summary>Consecutive sample pairs that do not cross a replenishment. A rise inside a cycle (a deposit into a recycler) is not withdrawal and counts as zero.</summary>
    private static List<Interval> Intervals(List<LevelSample> s, int capacity, AnalyticsOptions o)
    {
        var rise = Math.Max(o.ReplenishMinNotes, (int)Math.Ceiling(capacity * o.ReplenishCapacityShare));
        var list = new List<Interval>();
        for (var i = 1; i < s.Count; i++)
        {
            var a = s[i - 1];
            var b = s[i];
            if (b.Replenished || b.Count - a.Count >= rise)
            {
                continue;   // the cycle starts again at b
            }

            var h = (b.At - a.At).TotalHours;
            if (h <= 0)
            {
                continue;
            }

            list.Add(new Interval(a.At, b.At, h, Math.Max(0, a.Count - b.Count)));
        }

        return list;
    }

    /// <summary>Relative withdrawal rate for each day of the week (1 = average), or all 1 when the history is too short to trust a pattern.</summary>
    private static (double[] Profile, bool Applied) WeekdayProfile(List<Interval> all, AnalyticsOptions o)
    {
        var flat = Enumerable.Repeat(1.0, 7).ToArray();
        if (all.Count == 0 || (all[^1].End - all[0].Start).TotalDays < o.WeekdayProfileMinDays)
        {
            return (flat, false);
        }

        var cons = new double[7];
        var hrs = new double[7];
        foreach (var i in all)
        {
            var perHour = i.Consumed / i.Hours;
            var t = i.Start;
            var left = i.Hours;
            while (left > 0)
            {
                var step = Math.Min(1, left);
                var d = (int)t.UtcDateTime.DayOfWeek;
                cons[d] += perHour * step;
                hrs[d] += step;
                t = t.AddHours(step);
                left -= step;
            }
        }

        if (hrs.Any(h => h < 12) || cons.Sum() <= 0)
        {
            return (flat, false);   // a weekday seen for less than half a day in total says nothing
        }

        var overall = cons.Sum() / hrs.Sum();
        var p = new double[7];
        for (var d = 0; d < 7; d++)
        {
            p[d] = Math.Clamp(cons[d] / hrs[d] / overall, 0.3, 3.0);
        }

        var mean = p.Average();
        return ([.. p.Select(x => x / mean)], true);
    }

    /// <summary>The scale to apply to the rate for a busy and a quiet case, from how much whole-day withdrawals vary. Needs five full days.</summary>
    private static (double Hi, double Lo, bool Ok) DailySpread(List<Interval> recent)
    {
        var days = new Dictionary<DateOnly, (double Consumed, double Hours)>();
        foreach (var i in recent)
        {
            var mid = DateOnly.FromDateTime((i.Start + (i.End - i.Start) / 2).UtcDateTime);
            days.TryGetValue(mid, out var d);
            days[mid] = (d.Consumed + i.Consumed, d.Hours + i.Hours);
        }

        var full = days.Values.Where(d => d.Hours >= 20).Select(d => d.Consumed / d.Hours).ToList();
        if (full.Count < 5)
        {
            return (1, 1, false);
        }

        var mean = full.Average();
        if (mean <= 0)
        {
            return (1, 1, false);
        }

        var sd = Math.Sqrt(full.Sum(x => (x - mean) * (x - mean)) / (full.Count - 1));
        return (1 + sd / mean, Math.Max(0.25, 1 - sd / mean), true);
    }

    private static Confidence Rate(List<Interval> recent, double hours, bool weekly, bool spread)
    {
        if (weekly && spread && recent.Count >= 24)
        {
            return Confidence.High;
        }

        return hours >= 48 && recent.Count >= 8 ? Confidence.Medium : Confidence.Low;
    }
}
