namespace Atm360.Analytics;

/// <summary>What one cassette needs. <paramref name="NotesPerHour"/> is the measured withdrawal rate (from <see cref="CashForecast"/>).</summary>
public sealed record CassetteDemand(string Key, string? Currency, long FaceValue, int Capacity, int LowThreshold, int Count, double NotesPerHour);

public sealed record CapacityAdvice(
    string Key,
    string? Currency,
    double NotesPerDay,
    double? DemandPerDay,
    double DaysOfCoverWhenFull,
    double DaysOfCoverNow,
    int NotesForTargetCover,
    int NotesToLoad,
    bool Undersized,
    string Advice);

/// <summary>Sizes replenishment from measured demand: how many days a full cassette lasts, how many notes the target cover needs, and whether the cassette is too small for it.</summary>
public static class CapacityPlanner
{
    public static CapacityAdvice Advise(CassetteDemand d, AnalyticsOptions o)
    {
        var perDay = d.NotesPerHour * 24;
        if (perDay <= 0)
        {
            return new CapacityAdvice(d.Key, d.Currency, 0, null, double.PositiveInfinity, double.PositiveInfinity, 0, 0, false, "No withdrawals measured; nothing to plan.");
        }

        var usable = Math.Max(0, d.Capacity - d.LowThreshold);
        var fullCover = usable / perDay;
        var nowCover = Math.Max(0, d.Count - d.LowThreshold) / perDay;
        var needed = (int)Math.Ceiling((perDay * o.TargetCoverDays * (1 + o.SafetyMargin)) + d.LowThreshold);
        var load = Math.Max(0, Math.Min(d.Capacity, needed) - d.Count);
        var under = needed > d.Capacity;
        var advice = under
            ? $"The cassette holds {d.Capacity} notes but {o.TargetCoverDays:0.#} days of cover needs about {needed}. At this demand it must be filled every {fullCover:0.#} days, or a larger cassette or a second denomination is needed."
            : $"A full cassette lasts {fullCover:0.#} days; load {load} notes to cover {o.TargetCoverDays:0.#} days with a {o.SafetyMargin:P0} margin.";
        return new CapacityAdvice(d.Key, d.Currency, Math.Round(perDay, 1), d.FaceValue > 0 ? Math.Round(perDay * d.FaceValue, 0) : null, Math.Round(fullCover, 1), Math.Round(nowCover, 1), needed, load, under, advice);
    }
}
