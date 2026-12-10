namespace Atm360.Analytics;

/// <summary>A fault from alr.Alerts: when it started and, if it has ended, when. Open faults have no end.</summary>
public sealed record Fault(DateTimeOffset Start, DateTimeOffset? End, int Severity, string Type, string? DeviceKey = null);

/// <summary>Everything measured for one ATM over a window.</summary>
public sealed record AssetReliability(int Failures, IReadOnlyList<double> RepairMinutes, int OpenFailures, double DowntimeMinutes, double WindowMinutes);

public sealed record ReliabilityStats(
    int Assets,
    int Failures,
    int OpenFailures,
    double? Availability,
    double? MtbfHours,
    double? MttrMinutes,
    double? MedianRepairMinutes,
    double? P90RepairMinutes,
    double DowntimeMinutes,
    string Notes);

/// <summary>
/// MTTR, MTBF and availability from the alert record.
/// A <b>failure</b> is a fault of at least the configured severity. <b>MTTR</b> is the mean time from start to resolution of resolved failures (open ones are
/// counted separately, never guessed). <b>Downtime</b> is the time covered by outage-type faults (union per ATM, clipped to the window), so overlapping
/// faults are not counted twice. <b>Availability</b> = 1 − downtime / observed time. <b>MTBF</b> = uptime / failures, and is absent when there were none.
/// </summary>
public static class ReliabilityCalculator
{
    public static AssetReliability ForAsset(IEnumerable<Fault> faults, DateTimeOffset from, DateTimeOffset to, AnalyticsOptions o, DateTimeOffset now)
    {
        var all = faults.ToList();
        var edge = to < now ? to : now;
        var failures = all.Where(f => f.Severity >= o.FailureMinSeverity && f.Start >= from && f.Start < to).ToList();
        var repairs = failures.Where(f => f.End is not null).Select(f => Math.Max(0, (f.End!.Value - f.Start).TotalMinutes)).ToList();
        var outages = all.Where(f => o.OutageAlertTypes.Contains(f.Type, StringComparer.OrdinalIgnoreCase))
            .Select(f => (S: f.Start < from ? from : f.Start, E: Min(f.End ?? edge, edge)))
            .Where(x => x.E > x.S).OrderBy(x => x.S).ToList();
        double down = 0;
        DateTimeOffset? curEnd = null;
        DateTimeOffset? curStart = null;
        foreach (var (s, e) in outages)
        {
            if (curEnd is null || s > curEnd)
            {
                if (curStart is not null)
                {
                    down += (curEnd!.Value - curStart.Value).TotalMinutes;
                }

                curStart = s;
                curEnd = e;
            }
            else if (e > curEnd)
            {
                curEnd = e;
            }
        }

        if (curStart is not null)
        {
            down += (curEnd!.Value - curStart.Value).TotalMinutes;
        }

        var window = Math.Max(0, (edge - from).TotalMinutes);
        return new AssetReliability(failures.Count, repairs, failures.Count(f => f.End is null), Math.Min(down, window), window);
    }

    public static ReliabilityStats Aggregate(IReadOnlyCollection<AssetReliability> assets)
    {
        var observed = assets.Sum(a => a.WindowMinutes);
        var down = assets.Sum(a => a.DowntimeMinutes);
        var failures = assets.Sum(a => a.Failures);
        var repairs = assets.SelectMany(a => a.RepairMinutes).Order().ToList();
        double? availability = observed > 0 ? Math.Round(100 * (1 - down / observed), 3) : null;
        double? mtbf = failures > 0 && observed > 0 ? Math.Round((observed - down) / 60 / failures, 1) : null;
        double? mttr = repairs.Count > 0 ? Math.Round(repairs.Average(), 1) : null;
        double? median = repairs.Count > 0 ? Math.Round(PaperForecaster.Median(repairs), 1) : null;
        double? p90 = repairs.Count > 0 ? Math.Round(repairs[Math.Min(repairs.Count - 1, (int)Math.Ceiling(repairs.Count * 0.9) - 1)], 1) : null;
        var notes = failures == 0 ? "No failures in the window, so MTBF is not defined (the ATMs ran at least as long as the window)." : string.Empty;
        var open = assets.Sum(a => a.OpenFailures);
        if (open > 0)
        {
            notes += $"{(notes.Length > 0 ? " " : string.Empty)}{open} failure(s) are still open and are not in MTTR.";
        }

        return new ReliabilityStats(assets.Count, failures, open, availability, mtbf, mttr, median, p90, Math.Round(down, 1), notes);
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
