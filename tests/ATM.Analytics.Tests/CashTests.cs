using Atm360.Analytics;

namespace ATM.Analytics.Tests;

public class CashForecastTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);   // a Monday
    private static readonly AnalyticsOptions O = new();

    /// <summary>A cassette losing exactly <paramref name="perHour"/> notes an hour, sampled hourly.</summary>
    private static List<LevelSample> Steady(int startCount, double perHour, int hours, DateTimeOffset? from = null)
    {
        var t0 = from ?? Start;
        return [.. Enumerable.Range(0, hours + 1).Select(h => new LevelSample(t0.AddHours(h), (int)Math.Round(startCount - perHour * h), h == 0))];
    }

    [Fact]
    public void A_steady_withdrawal_gives_the_expected_low_and_empty_times()
    {
        var s = Steady(2000, 10, 48);                       // 1520 left after 48 h
        var now = Start.AddHours(48);
        var f = CashForecaster.Forecast(s, 2000, 100, now, O);
        Assert.Equal(ForecastStatus.Forecast, f.Status);
        Assert.Equal(10, f.NotesPerHour!.Value, 0.5);
        Assert.Equal(now.AddHours((1520 - 100) / 10.0), f.LowAt!.Value, TimeSpan.FromHours(2));
        Assert.Equal(now.AddHours(152), f.EmptyAt!.Value, TimeSpan.FromHours(2));
        Assert.False(f.WeekdayPatternApplied);
        Assert.Equal(Confidence.Medium, f.Confidence);
    }

    [Fact]
    public void Too_little_history_says_so_instead_of_guessing()
    {
        var f = CashForecaster.Forecast(Steady(2000, 10, 2), 2000, 100, Start.AddHours(2), O);
        Assert.Equal(ForecastStatus.InsufficientData, f.Status);
        Assert.Null(f.LowAt);
        Assert.Equal(Confidence.None, f.Confidence);
        Assert.Equal(ForecastStatus.InsufficientData, CashForecaster.Forecast([], 2000, 100, Start, O).Status);
    }

    [Fact]
    public void The_rate_spans_replenishments_but_the_refill_jump_itself_is_never_counted()
    {
        var before = Steady(2000, 20, 30);                    // heavy withdrawals, ends at 1400
        var refill = Steady(2000, 5, 30, Start.AddHours(31));  // refilled to 2000, then light withdrawals
        var all = before.Concat(refill).ToList();
        var f = CashForecaster.Forecast(all, 2000, 100, Start.AddHours(61), O);
        Assert.Equal(12.5, f.NotesPerHour!.Value, 0.2);        // (600 + 150) notes over 60 hours; the +600 refill is not netted off
    }

    [Fact]
    public void A_big_rise_is_treated_as_a_replenishment_even_when_the_flag_is_missing()
    {
        var s = Steady(2000, 20, 20);
        s.AddRange(Enumerable.Range(0, 20).Select(h => new LevelSample(Start.AddHours(21 + h), 2000 - 4 * h, false)));
        var f = CashForecaster.Forecast(s, 2000, 100, Start.AddHours(40), O);
        Assert.InRange(f.NotesPerHour!.Value, 11, 13);          // the rise between hours 20 and 21 would have made the rate negative if counted
    }

    [Fact]
    public void A_small_rise_inside_a_cycle_is_a_deposit_not_a_refill()
    {
        var s = new List<LevelSample>();
        for (var h = 0; h <= 24; h++)
        {
            s.Add(new LevelSample(Start.AddHours(h), 2000 - 10 * h + (h >= 12 ? 20 : 0), h == 0));   // +20 notes deposited at hour 12
        }

        var f = CashForecaster.Forecast(s, 2000, 100, Start.AddHours(24), O);
        Assert.Equal(ForecastStatus.Forecast, f.Status);
        Assert.InRange(f.NotesPerHour!.Value, 8, 10.5);       // the deposit is ignored, withdrawals are not netted against it
    }

    [Fact]
    public void A_cassette_that_is_not_going_down_is_not_depleting()
    {
        var s = Enumerable.Range(0, 30).Select(h => new LevelSample(Start.AddHours(h), 1500, h == 0)).ToList();
        var f = CashForecaster.Forecast(s, 2000, 100, Start.AddHours(30), O);
        Assert.Equal(ForecastStatus.NotDepleting, f.Status);
        Assert.Null(f.EmptyAt);
    }

    [Fact]
    public void Already_low_and_already_empty_are_reported_as_they_are()
    {
        Assert.Equal(ForecastStatus.AlreadyLow, CashForecaster.Forecast([new(Start, 80, false)], 2000, 100, Start, O).Status);
        Assert.Equal(ForecastStatus.AlreadyEmpty, CashForecaster.Forecast([new(Start, 0, false)], 2000, 100, Start, O).Status);
    }

    [Fact]
    public void A_slow_cassette_is_beyond_the_horizon()
    {
        var f = CashForecaster.Forecast(Steady(2000, 0.5, 48), 2000, 100, Start.AddHours(48), O);
        Assert.Equal(ForecastStatus.BeyondHorizon, f.Status);
        Assert.Null(f.LowAt);
    }

    [Fact]
    public void Weekends_busier_than_weekdays_bring_the_forecast_forward()
    {
        // three weeks of hourly samples: Saturday and Sunday take 30 a hour, other days 10
        var s = new List<LevelSample>();
        var count = 30_000.0;
        for (var h = 0; h <= 21 * 24; h++)
        {
            var t = Start.AddHours(h);
            s.Add(new LevelSample(t, (int)count, h == 0));
            count -= t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 30 : 10;
        }

        var now = s[^1].At;                                    // Monday 00:00
        var withPattern = CashForecaster.Forecast(s, 30_000, 100, now, new AnalyticsOptions { RateLookbackDays = 21, HorizonDays = 90 });
        Assert.True(withPattern.WeekdayPatternApplied);
        var flat = CashForecaster.Forecast(s, 30_000, 100, now, new AnalyticsOptions { RateLookbackDays = 21, HorizonDays = 90, WeekdayProfileMinDays = 60 });
        Assert.False(flat.WeekdayPatternApplied);
        Assert.Equal(withPattern.NotesPerHour!.Value, flat.NotesPerHour!.Value, 0.01);
        Assert.NotEqual(withPattern.LowAt, flat.LowAt);        // the pattern changes the date, the average does not
        // Real consumption from Monday: 5 weekdays of 240 and a weekend of 1440 repeat weekly, 2640 per week
        var remaining = (double)s[^1].Count - 100;
        var weeks = remaining / 2640;
        Assert.Equal(now.AddDays(weeks * 7).ToUnixTimeSeconds(), withPattern.LowAt!.Value.ToUnixTimeSeconds(), TimeSpan.FromDays(1.5).TotalSeconds);
    }

    [Fact]
    public void Varying_days_give_a_range_that_brackets_the_estimate()
    {
        var s = new List<LevelSample>();
        var count = 12_000.0;
        for (var h = 0; h <= 10 * 24; h++)
        {
            s.Add(new LevelSample(Start.AddHours(h), (int)count, h == 0));
            count -= (h / 24) % 2 == 0 ? 6 : 14;                // alternating light and heavy days
        }

        var f = CashForecaster.Forecast(s, 12_000, 100, s[^1].At, new AnalyticsOptions { HorizonDays = 90 });
        Assert.NotNull(f.EarliestEmptyAt);
        Assert.NotNull(f.LatestEmptyAt);
        Assert.True(f.EarliestEmptyAt < f.EmptyAt);
        Assert.True(f.EmptyAt < f.LatestEmptyAt);
    }

    [Fact]
    public void A_stale_last_sample_projects_from_now_not_from_the_past()
    {
        var s = Steady(2000, 10, 48);
        var now = Start.AddDays(10);
        var f = CashForecaster.Forecast(s, 2000, 100, now, O);
        Assert.True(f.LowAt is null || f.LowAt > now);
    }

    [Fact]
    public void Options_validation()
    {
        Assert.Empty(new AnalyticsOptions().Validate());
        Assert.NotEmpty(new AnalyticsOptions { MinSamples = 1 }.Validate());
        Assert.NotEmpty(new AnalyticsOptions { HorizonDays = 0 }.Validate());
        Assert.NotEmpty(new AnalyticsOptions { FailureMinSeverity = 9 }.Validate());
    }
}
