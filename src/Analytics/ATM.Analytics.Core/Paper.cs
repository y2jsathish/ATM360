namespace Atm360.Analytics;

/// <summary>One time the receipt paper ran low: when the PaperLow or PaperOut alert first appeared and, if it has, when it was resolved (a new roll).</summary>
public sealed record PaperCycle(DateTimeOffset LowAt, DateTimeOffset? ResolvedAt);

public enum PaperStatus
{
    InsufficientData,

    /// <summary>The paper is low or out right now.</summary>
    LowNow,

    Forecast,
}

public sealed record PaperForecast(PaperStatus Status, Confidence Confidence, DateTimeOffset? NextLowAt, double? MedianDaysBetween, int Cycles, string Basis);

/// <summary>
/// ATM360 does not measure how much paper is left (the devices report only OK, Low and Out), so paper is predicted from history: how long a roll
/// lasted last time. The next "low" is the last roll change plus the median roll life. It is a schedule estimate, not a gauge.
/// </summary>
public static class PaperForecaster
{
    /// <summary>PaperLow and PaperOut alerts of one ATM become cycles: an alert that starts while the previous one is still open belongs to the same cycle.</summary>
    public static IReadOnlyList<PaperCycle> Cycles(IEnumerable<(DateTimeOffset Start, DateTimeOffset? End)> alerts)
    {
        var list = new List<PaperCycle>();
        foreach (var (start, end) in alerts.OrderBy(a => a.Start))
        {
            if (list.Count > 0 && (list[^1].ResolvedAt is null || start <= list[^1].ResolvedAt))
            {
                var prev = list[^1];
                list[^1] = prev with { ResolvedAt = prev.ResolvedAt is null || end is null ? null : (end > prev.ResolvedAt ? end : prev.ResolvedAt) };
            }
            else
            {
                list.Add(new PaperCycle(start, end));
            }
        }

        return list;
    }

    public static PaperForecast Forecast(IReadOnlyList<PaperCycle> cycles, DateTimeOffset now)
    {
        var c = cycles.OrderBy(x => x.LowAt).ToList();
        if (c.Count > 0 && c[^1].ResolvedAt is null)
        {
            return new PaperForecast(PaperStatus.LowNow, Confidence.High, null, null, c.Count, "Paper is low or out now.");
        }

        var gaps = new List<double>();
        for (var i = 1; i < c.Count; i++)
        {
            gaps.Add((c[i].LowAt - c[i - 1].LowAt).TotalDays);
        }

        gaps = [.. gaps.TakeLast(6)];
        if (gaps.Count < 2)
        {
            return new PaperForecast(PaperStatus.InsufficientData, Confidence.None, null, null, c.Count, $"{c.Count} paper-low events recorded; at least 3 are needed to estimate how long a roll lasts.");
        }

        var median = Median(gaps);
        var next = c[^1].LowAt + TimeSpan.FromDays(median);
        var spread = gaps.Max() - gaps.Min();
        var confidence = gaps.Count >= 4 && spread <= median * 0.5 ? Confidence.Medium : Confidence.Low;
        return new PaperForecast(PaperStatus.Forecast, confidence, next < now ? now : next, Math.Round(median, 1), c.Count,
            $"Median roll life {median:0.#} days over the last {gaps.Count} rolls (shortest {gaps.Min():0.#}, longest {gaps.Max():0.#}); last low on {c[^1].LowAt:yyyy-MM-dd}.{(next < now ? " That date has passed, so the paper is due now." : string.Empty)}");
    }

    internal static double Median(IReadOnlyList<double> v)
    {
        var s = v.Order().ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[(s.Count / 2) - 1] + s[s.Count / 2]) / 2;
    }
}
