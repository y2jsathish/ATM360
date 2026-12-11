using Atm360.AssetManagement;
using Atm360.Compliance;

namespace Atm360.CapacityPlanning;

public static class HealthCalculator
{
    public static HealthClass Classify(TerminalStatus? s)
    {
        if (s is null)
        {
            return HealthClass.NoStatus;
        }

        return s.Connectivity switch
        {
            LiveConnectivity.Disconnected => HealthClass.Disconnected,
            LiveConnectivity.Silent => HealthClass.Silent,
            LiveConnectivity.Connected => s.Operational switch
            {
                LiveOperational.InService => HealthClass.InService,
                LiveOperational.Degraded => HealthClass.Degraded,
                LiveOperational.OutOfService => HealthClass.OutOfService,
                LiveOperational.Maintenance => HealthClass.Maintenance,
                _ => HealthClass.Unknown,
            },
            _ => HealthClass.Unknown,
        };
    }

    public static double? Availability(int inService, int degraded, int outOfService, int disconnected, int silent)
    {
        var up = inService + degraded;
        var total = up + outOfService + disconnected + silent;
        return total == 0 ? null : Math.Round(100.0 * up / total, 2);
    }

    private sealed record Row(Asset Asset, HealthClass? Class, TerminalStatus? Status);

    /// <summary>Only operational assets (Active or Maintenance) are counted. An Active asset with no terminal id is "unlinked". A Maintenance asset counts as maintenance whatever its live status says.</summary>
    public static FleetHealthReport Build(IReadOnlyCollection<Asset> assets, IReadOnlyCollection<TerminalStatus> statuses, DateTimeOffset now, bool truncated, int topOutages = 20)
    {
        var map = new Dictionary<string, TerminalStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in statuses)
        {
            map[s.TerminalId] = s;
        }

        var rows = new List<Row>();
        foreach (var a in assets.Where(a => AssetLifecycle.IsOperational(a.State)))
        {
            TerminalStatus? st = null;
            if (!string.IsNullOrWhiteSpace(a.TerminalId))
            {
                map.TryGetValue(a.TerminalId, out st);
            }

            if (a.State == AssetState.Maintenance)
            {
                rows.Add(new Row(a, HealthClass.Maintenance, st));
            }
            else if (string.IsNullOrWhiteSpace(a.TerminalId))
            {
                rows.Add(new Row(a, null, null));
            }
            else
            {
                rows.Add(new Row(a, Classify(st), st));
            }
        }

        IReadOnlyList<HealthGroup> Group(Func<Row, string> key) =>
            [.. rows.GroupBy(key, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => new HealthGroup(g.Key, Count(g)))];

        var outages = rows
            .Where(r => r.Status is not null && r.Class is HealthClass.OutOfService or HealthClass.Disconnected or HealthClass.Silent)
            .Select(r => new Outage(r.Asset.Id, r.Asset.TerminalId!, r.Asset.BankCode, r.Asset.RegionCode, r.Class!.Value, r.Status!.SinceUtc, Math.Round(Math.Max(0, (now - r.Status.SinceUtc).TotalHours), 1)))
            .OrderByDescending(o => o.Hours)
            .Take(Math.Clamp(topOutages, 0, 200))
            .ToList();

        return new FleetHealthReport(now, truncated, Count(rows), Group(r => r.Asset.BankCode.ToUpperInvariant()), Group(r => r.Asset.RegionCode), Group(r => r.Asset.Vendor.ToString()), outages);
    }

    private static HealthCounts Count(IEnumerable<Row> rows)
    {
        int n = 0, ins = 0, deg = 0, oos = 0, dis = 0, sil = 0, mnt = 0, unk = 0, nos = 0, unl = 0;
        foreach (var r in rows)
        {
            n++;
            switch (r.Class)
            {
                case null:
                    unl++;
                    break;
                case HealthClass.InService:
                    ins++;
                    break;
                case HealthClass.Degraded:
                    deg++;
                    break;
                case HealthClass.OutOfService:
                    oos++;
                    break;
                case HealthClass.Disconnected:
                    dis++;
                    break;
                case HealthClass.Silent:
                    sil++;
                    break;
                case HealthClass.Maintenance:
                    mnt++;
                    break;
                case HealthClass.NoStatus:
                    nos++;
                    break;
                default:
                    unk++;
                    break;
            }
        }

        return new HealthCounts(n, ins, deg, oos, dis, sil, mnt, unk, nos, unl, Availability(ins, deg, oos, dis, sil));
    }
}

public static class CapacityPlanner
{
    internal static DateTimeOffset QuarterStart(DateTimeOffset d)
    {
        var u = d.UtcDateTime;
        return new DateTimeOffset(u.Year, ((u.Month - 1) / 3 * 3) + 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public static string QuarterLabel(DateTimeOffset d)
    {
        var u = d.UtcDateTime;
        return $"{u.Year:D4}-Q{((u.Month - 1) / 3) + 1}";
    }

    public static string QuarterLabel(int year, int quarter) => $"{year:D4}-Q{quarter}";

    private static string MonthLabel(DateTimeOffset d) => $"{d.UtcDateTime.Year:D4}-{d.UtcDateTime.Month:D2}";

    private static DateTimeOffset MonthStart(DateTimeOffset d) => new(d.UtcDateTime.Year, d.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Additions are counted in the month the asset was commissioned (or created if it was never commissioned). Removals are counted in the month an asset last changed after it reached Decommissioned or Disposed, which is approximate. The projection adds the average net change to today's operational count.</summary>
    public static GrowthForecast Growth(IReadOnlyCollection<Asset> assets, DateTimeOffset now, int historyMonths, int projectMonths)
    {
        var thisMonth = MonthStart(now);
        var history = new List<GrowthPoint>();
        for (var i = historyMonths; i >= 1; i--)
        {
            var m = thisMonth.AddMonths(-i);
            var label = MonthLabel(m);
            var added = assets.Count(a => MonthLabel(a.CommissionedUtc ?? a.CreatedUtc) == label);
            var removed = assets.Count(a => a.State is AssetState.Decommissioned or AssetState.Disposed && MonthLabel(a.ModifiedUtc) == label);
            history.Add(new GrowthPoint(label, added, removed));
        }

        var avgAdded = history.Count == 0 ? 0 : history.Average(h => (double)h.Added);
        var avgRemoved = history.Count == 0 ? 0 : history.Average(h => (double)h.Removed);
        var current = assets.Count(a => AssetLifecycle.IsOperational(a.State));
        var projection = new List<GrowthProjection>();
        for (var k = 1; k <= projectMonths; k++)
        {
            projection.Add(new GrowthProjection(MonthLabel(thisMonth.AddMonths(k)), (int)Math.Max(0, Math.Round(current + ((avgAdded - avgRemoved) * k)))));
        }

        return new GrowthForecast(current, history, Math.Round(avgAdded, 2), Math.Round(avgRemoved, 2), projection);
    }

    /// <summary>An operational asset falls due at the earlier of "age years after commissioning" and its model's end of support. Assets already due are "Overdue". Planned units come from the refresh plans.</summary>
    public static RefreshForecast Refresh(IReadOnlyCollection<Asset> assets, IReadOnlyList<ModelLifecycle> models, IReadOnlyCollection<RefreshPlan> plans, DateTimeOffset now, CapacityOptions o)
    {
        var first = QuarterStart(now);
        var window = new List<string>();
        for (var i = 0; i < o.ForecastQuarters; i++)
        {
            window.Add(QuarterLabel(first.AddMonths(3 * i)));
        }

        var order = new Dictionary<string, int> { ["Overdue"] = -1 };
        for (var i = 0; i < window.Count; i++)
        {
            order[window[i]] = i;
        }

        var due = new Dictionary<(string Bank, string Period), (int Age, int Support)>();
        var live = 0;
        var overdue = 0;
        foreach (var a in assets.Where(a => AssetLifecycle.IsOperational(a.State)))
        {
            live++;
            var start = a.CommissionedUtc ?? a.ReceivedUtc ?? a.CreatedUtc;
            var byAge = start.AddYears(o.RefreshAgeYears);
            var support = VendorService.ModelFor(a, models)?.EndOfSupportUtc;
            var bySupport = support is { } s && s < byAge;
            var when = bySupport ? support!.Value : byAge;
            var period = when <= now ? "Overdue" : QuarterLabel(when);
            if (!order.ContainsKey(period))
            {
                continue;
            }

            if (period == "Overdue")
            {
                overdue++;
            }

            var key = (a.BankCode.ToUpperInvariant(), period);
            var cur = due.GetValueOrDefault(key);
            due[key] = bySupport ? (cur.Age, cur.Support + 1) : (cur.Age + 1, cur.Support);
        }

        var planned = new Dictionary<(string Bank, string Period), int>();
        foreach (var p in plans)
        {
            var period = QuarterLabel(p.Year, p.Quarter);
            if (order.ContainsKey(period) && period != "Overdue")
            {
                var key = (p.BankCode.ToUpperInvariant(), period);
                planned[key] = planned.GetValueOrDefault(key) + p.Units;
            }
        }

        var rows = due.Keys.Concat(planned.Keys).Distinct()
            .OrderBy(k => k.Bank, StringComparer.Ordinal).ThenBy(k => order[k.Period])
            .Select(k =>
            {
                var d = due.GetValueOrDefault(k);
                var pl = planned.GetValueOrDefault(k);
                var total = d.Age + d.Support;
                return new RefreshRow(k.Period, k.Bank, total, d.Age, d.Support, pl, total - pl);
            })
            .ToList();
        return new RefreshForecast(now, o.RefreshAgeYears, live, overdue, rows);
    }
}
