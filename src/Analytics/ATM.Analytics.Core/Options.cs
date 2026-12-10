namespace Atm360.Analytics;

/// <summary>Every threshold the analytics use. Defaults are starting points a bank is expected to tune.</summary>
public sealed class AnalyticsOptions
{
    public const string SectionName = "Analytics";

    /// <summary>Most recent history used to measure the withdrawal rate.</summary>
    public int RateLookbackDays { get; set; } = 7;

    /// <summary>Fewest level samples in the current replenishment cycle before a forecast is made.</summary>
    public int MinSamples { get; set; } = 4;

    /// <summary>Shortest span of the current cycle that is enough to measure a rate.</summary>
    public TimeSpan MinSpan { get; set; } = TimeSpan.FromHours(6);

    /// <summary>History needed before the day-of-week pattern is applied; below it the average rate is used flat.</summary>
    public int WeekdayProfileMinDays { get; set; } = 14;

    /// <summary>A forecast further away than this is reported as "beyond the horizon" instead of a date.</summary>
    public int HorizonDays { get; set; } = 21;

    /// <summary>A rise of at least this share of capacity (or <see cref="ReplenishMinNotes"/> notes) between two samples is a replenishment.</summary>
    public double ReplenishCapacityShare { get; set; } = 0.25;

    public int ReplenishMinNotes { get; set; } = 50;

    /// <summary>Alert severity from which a fault counts as a failure (4 = Major).</summary>
    public int FailureMinSeverity { get; set; } = 4;

    /// <summary>Alert types during which the ATM cannot serve customers, for availability.</summary>
    public List<string> OutageAlertTypes { get; set; } = ["AtmOffline", "DeviceOutOfService", "CashEmpty"];

    /// <summary>Same fault this many times in the window is "recurring".</summary>
    public int RecurringMinCount { get; set; } = 3;

    public int RecurringWindowDays { get; set; } = 30;

    /// <summary>Days of withdrawals a replenishment should cover (capacity planning).</summary>
    public double TargetCoverDays { get; set; } = 7;

    /// <summary>Extra notes held back for a busy period, as a share of the forecast demand.</summary>
    public double SafetyMargin { get; set; } = 0.2;

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (RateLookbackDays is < 1 or > 60) { e.Add("RateLookbackDays must be 1 to 60."); }
        if (MinSamples < 2) { e.Add("MinSamples must be at least 2."); }
        if (MinSpan < TimeSpan.FromHours(1)) { e.Add("MinSpan must be at least 1 hour."); }
        if (WeekdayProfileMinDays < 7) { e.Add("WeekdayProfileMinDays must be at least 7."); }
        if (HorizonDays is < 1 or > 90) { e.Add("HorizonDays must be 1 to 90."); }
        if (ReplenishCapacityShare is <= 0 or > 1 || ReplenishMinNotes < 1) { e.Add("The replenishment thresholds are out of range."); }
        if (FailureMinSeverity is < 1 or > 5) { e.Add("FailureMinSeverity must be 1 to 5."); }
        if (RecurringMinCount < 2 || RecurringWindowDays < 1) { e.Add("The recurring-fault thresholds are out of range."); }
        if (TargetCoverDays <= 0 || SafetyMargin is < 0 or > 2) { e.Add("The capacity planning settings are out of range."); }
        return e;
    }
}

public enum Confidence
{
    None,
    Low,
    Medium,
    High,
}
