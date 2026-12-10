using Atm360.Analytics;

namespace ATM.Analytics.Tests;

public class PaperTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_next_low_is_the_last_one_plus_the_median_roll_life()
    {
        var cycles = new[] { 0, 10, 21, 30, 40 }.Select(d => new PaperCycle(T.AddDays(d), T.AddDays(d).AddHours(5))).ToList();
        var f = PaperForecaster.Forecast(cycles, T.AddDays(41));
        Assert.Equal(PaperStatus.Forecast, f.Status);
        Assert.Equal(10, f.MedianDaysBetween);
        Assert.Equal(T.AddDays(50), f.NextLowAt);
        Assert.Equal(Confidence.Medium, f.Confidence);
    }

    [Fact]
    public void An_open_cycle_means_paper_is_low_now_and_few_cycles_means_no_estimate()
    {
        Assert.Equal(PaperStatus.LowNow, PaperForecaster.Forecast([new(T, null)], T).Status);
        var few = PaperForecaster.Forecast([new(T, T.AddHours(1)), new(T.AddDays(9), T.AddDays(9))], T.AddDays(10));
        Assert.Equal(PaperStatus.InsufficientData, few.Status);
        Assert.Null(few.NextLowAt);
    }

    [Fact]
    public void An_overdue_estimate_is_due_now_and_erratic_roll_life_lowers_confidence()
    {
        var cycles = new[] { 0, 2, 20, 23 }.Select(d => new PaperCycle(T.AddDays(d), T.AddDays(d).AddHours(1))).ToList();
        var f = PaperForecaster.Forecast(cycles, T.AddDays(90));
        Assert.Equal(T.AddDays(90), f.NextLowAt);
        Assert.Equal(Confidence.Low, f.Confidence);
    }
}

public class ReliabilityTests
{
    private static readonly DateTimeOffset From = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddDays(10);
    private static readonly AnalyticsOptions O = new();

    private static Fault F(double startH, double? endH, int sev = 4, string type = "HardwareError", string? dev = "D") =>
        new(From.AddHours(startH), endH is null ? null : From.AddHours(endH.Value), sev, type, dev);

    [Fact]
    public void Mttr_is_the_mean_of_resolved_failures_and_open_ones_are_counted_apart()
    {
        var a = ReliabilityCalculator.ForAsset([F(10, 12), F(50, 54), F(100, null), F(120, 121, sev: 2)], From, To, O, To);
        Assert.Equal(3, a.Failures);                  // the Warning is not a failure
        Assert.Equal(1, a.OpenFailures);
        var s = ReliabilityCalculator.Aggregate([a]);
        Assert.Equal(180, s.MttrMinutes);             // (120 + 240) / 2
        Assert.Equal(180, s.MedianRepairMinutes);
        Assert.Contains("still open", s.Notes);
    }

    [Fact]
    public void Availability_counts_the_union_of_outages_once_and_clips_to_the_window()
    {
        var faults = new[]
        {
            F(0, 10, type: "AtmOffline", dev: null),
            F(5, 15, type: "CashEmpty"),                   // overlaps: union is 0 to 15
            F(-20, 2, type: "DeviceOutOfService"),         // starts before the window: clipped to 0
            F(100, 110, type: "HardwareError"),            // not an outage type
        };
        var a = ReliabilityCalculator.ForAsset(faults, From, To, O, To);
        Assert.Equal(15 * 60, a.DowntimeMinutes);
        var s = ReliabilityCalculator.Aggregate([a]);
        Assert.Equal(Math.Round(100 * (1 - 15.0 / 240), 3), s.Availability);
    }

    [Fact]
    public void An_open_outage_runs_to_now_not_to_the_end_of_the_window()
    {
        var now = From.AddDays(2);
        var a = ReliabilityCalculator.ForAsset([F(24, null, type: "AtmOffline", dev: null)], From, To, O, now);
        Assert.Equal(24 * 60, a.DowntimeMinutes);
        Assert.Equal(2 * 24 * 60, a.WindowMinutes);   // an ATM is observed only up to now
    }

    [Fact]
    public void Mtbf_is_uptime_over_failures_across_the_fleet_and_absent_without_failures()
    {
        var a = ReliabilityCalculator.ForAsset([F(1, 2), F(100, 101), F(200, 201, type: "AtmOffline", dev: null)], From, To, O, To);
        var b = ReliabilityCalculator.ForAsset([], From, To, O, To);
        var s = ReliabilityCalculator.Aggregate([a, b]);
        Assert.Equal(2, s.Assets);
        Assert.Equal(3, s.Failures);
        Assert.Equal(Math.Round((2 * 240.0 - 1) / 3, 1), s.MtbfHours);
        var none = ReliabilityCalculator.Aggregate([b]);
        Assert.Null(none.MtbfHours);
        Assert.Null(none.MttrMinutes);
        Assert.Equal(100, none.Availability);
        Assert.Contains("MTBF is not defined", none.Notes);
        Assert.Null(ReliabilityCalculator.Aggregate([]).Availability);
    }

    [Fact]
    public void The_ninetieth_percentile_repair_time_is_reported()
    {
        var faults = Enumerable.Range(1, 10).Select(i => F(i * 10, (i * 10) + i)).ToList();   // repairs of 1..10 hours
        var s = ReliabilityCalculator.Aggregate([ReliabilityCalculator.ForAsset(faults, From, To, O, To)]);
        Assert.Equal(540, s.P90RepairMinutes);                                                    // 9 hours
        Assert.Equal(330, s.MttrMinutes);
    }
}

public class FaultAnalysisTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly AnalyticsOptions O = new();

    private static Fault F(double daysAgo, int sev = 4, string type = "MechanicalError", string? dev = "Dispenser", bool open = false) =>
        new(Now.AddDays(-daysAgo), open ? null : Now.AddDays(-daysAgo).AddHours(2), sev, type, dev);

    [Fact]
    public void The_same_fault_three_times_in_thirty_days_is_recurring_and_a_speeding_up_pattern_is_flagged()
    {
        var r = FaultAnalysis.Recurring([F(28), F(20), F(12), F(6), F(3), F(1.5), F(0.5, type: "PaperOut", dev: "Printer")], Now, O);
        var one = Assert.Single(r);
        Assert.Equal("MechanicalError", one.Type);
        Assert.Equal(6, one.Count);
        Assert.Equal(RecurrenceTrend.Accelerating, one.Trend);
        Assert.Equal(120, one.MeanRepairMinutes);
    }

    [Fact]
    public void Faults_outside_the_window_or_below_the_count_are_not_recurring_and_a_regular_pattern_is_steady()
    {
        Assert.Empty(FaultAnalysis.Recurring([F(40), F(35), F(33), F(10), F(5)], Now, O));
        Assert.Equal(RecurrenceTrend.Steady, Assert.Single(FaultAnalysis.Recurring([F(28), F(21), F(14), F(7)], Now, O)).Trend);
    }

    [Fact]
    public void A_quiet_atm_scores_low_and_a_failing_one_scores_high_with_reasons()
    {
        Assert.Equal(0, FaultAnalysis.Risk([], Now, O).Score);
        Assert.Equal(RiskBand.Low, FaultAnalysis.Risk([F(25)], Now, O).Band);

        var bad = FaultAnalysis.Risk([F(25), F(20), F(6), F(4), F(2), F(0.2, sev: 5, open: true)], Now, O);
        Assert.Equal(RiskBand.Critical, bad.Band);
        Assert.Equal(100, bad.Score);
        Assert.Contains(bad.Reasons, r => r.Contains("recurring", StringComparison.OrdinalIgnoreCase) || r.Contains("times in 30 days", StringComparison.Ordinal));
        Assert.Contains(bad.Reasons, r => r.Contains("still open", StringComparison.Ordinal));
    }

    [Fact]
    public void The_score_is_the_sum_of_its_stated_reasons()
    {
        var r = FaultAnalysis.Risk([F(3), F(1)], Now, O);     // two failures this week, nothing earlier
        Assert.Equal(30, r.Score);
        Assert.Equal(RiskBand.Medium, r.Band);
        Assert.Single(r.Reasons);
    }

    [Fact]
    public void A_faster_rate_than_before_adds_points()
    {
        var steady = FaultAnalysis.Risk([F(25), F(18), F(11), F(3)], Now, O);
        var faster = FaultAnalysis.Risk([F(25), F(3), F(2.5), F(2)], Now, O);
        Assert.True(faster.Score > steady.Score);
    }

    [Fact]
    public void Low_severity_faults_do_not_count_as_failures()
    {
        Assert.Equal(0, FaultAnalysis.Risk([F(1, sev: 2), F(2, sev: 3), F(3, sev: 1)], Now, O).Score);
    }
}

public class CapacityTests
{
    private static readonly AnalyticsOptions O = new();

    [Fact]
    public void A_cassette_that_covers_the_target_needs_a_partial_load()
    {
        var a = CapacityPlanner.Advise(new CassetteDemand("1", "AED", 100, 2000, 100, 500, 8), O);   // 192 notes a day
        Assert.Equal(192, a.NotesPerDay);
        Assert.Equal(19_200, a.DemandPerDay);
        Assert.Equal(9.9, a.DaysOfCoverWhenFull);
        Assert.Equal(2.1, a.DaysOfCoverNow);
        Assert.Equal((int)Math.Ceiling((192 * 7 * 1.2) + 100), a.NotesForTargetCover);
        Assert.False(a.Undersized);
        Assert.Equal(a.NotesForTargetCover - 500, a.NotesToLoad);
    }

    [Fact]
    public void A_cassette_too_small_for_its_demand_is_flagged()
    {
        var a = CapacityPlanner.Advise(new CassetteDemand("1", "AED", 50, 1000, 100, 1000, 30), O);   // 720 a day: 1.25 days when full
        Assert.True(a.Undersized);
        Assert.Contains("larger cassette", a.Advice);
        Assert.Equal(0, a.NotesToLoad);                       // it is already full
    }

    [Fact]
    public void No_demand_means_nothing_to_plan()
    {
        var a = CapacityPlanner.Advise(new CassetteDemand("1", null, 0, 2000, 100, 500, 0), O);
        Assert.Null(a.DemandPerDay);
        Assert.False(a.Undersized);
    }
}
