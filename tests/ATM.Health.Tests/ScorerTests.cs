using Atm360.Health;

namespace Atm360.Health.Tests;

public class ScorerTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
    private readonly HealthScorer _s = new();

    private static HeartbeatFact Hb(int ageSeconds = 5, int? buffered = 0, int? offsetMs = 0, long? uptime = 86_400) => new(Now.AddSeconds(-ageSeconds), buffered, offsetMs, uptime);

    private static AtmHealthInput In(HeartbeatFact? hb = null, string? os = "Windows 10 IoT Enterprise LTSC", bool cash = true, bool siu = true, HealthState? prev = null, params ActiveAlertFact[] alerts) =>
        new() { AtmId = 1, NowUtc = Now, Heartbeat = hb ?? Hb(), OperatingSystem = os, HasCashDevice = cash, HasSecurityDevice = siu, Alerts = alerts, PreviousState = prev };

    private static ActiveAlertFact A(string type, byte sev) => new(type, sev);

    [Fact]
    public void A_clean_ATM_scores_100_in_every_category_and_is_healthy()
    {
        var r = _s.Score(In());
        Assert.Equal(100, r.Overall);
        Assert.Equal(HealthState.Healthy, r.State);
        Assert.All(Enum.GetValues<HealthCategory>(), c => Assert.Equal(100, r.Score(c)));
        Assert.Empty(r.Reasons);
    }

    [Fact]
    public void An_ATM_that_never_reported_and_has_no_alerts_has_no_score_and_is_unknown()
    {
        var r = _s.Score(new AtmHealthInput { AtmId = 1, NowUtc = Now });
        Assert.Null(r.Overall);
        Assert.Equal(HealthState.Unknown, r.State);
        Assert.All(Enum.GetValues<HealthCategory>(), c => Assert.Null(r.Score(c)));
        Assert.Single(r.Reasons);
    }

    [Fact]
    public void An_alert_lowers_only_its_own_category_by_the_penalty_for_its_severity()
    {
        var r = _s.Score(In(alerts: A("CashLow", 3)));
        Assert.Equal(90, r.Score(HealthCategory.Cash));
        Assert.Equal(100, r.Score(HealthCategory.Device));
        Assert.Equal(98, r.Overall);   // 20 weight x 10 points of 100 total weight = 2 points
    }

    [Fact]
    public void The_same_alert_type_on_two_devices_counts_once_at_its_worst_severity()
    {
        var r = _s.Score(In(alerts: [A("PaperLow", 2), A("PaperLow", 3)]));
        Assert.Equal(90, r.Score(HealthCategory.Device));
    }

    [Fact]
    public void Different_alert_types_add_up_and_the_category_floors_at_zero()
    {
        var r = _s.Score(In(alerts: [A("HardwareError", 5), A("MechanicalError", 5), A("PaperOut", 4)]));
        Assert.Equal(0, r.Score(HealthCategory.Device));
    }

    [Fact]
    public void An_unlisted_alert_type_counts_against_the_device()
    {
        Assert.Equal(75, _s.Score(In(alerts: A("SomethingNew", 4))).Score(HealthCategory.Device));
    }

    [Theory]
    [InlineData(5, 100)]
    [InlineData(60, 60)]
    [InlineData(119, 60)]
    [InlineData(120, 0)]
    [InlineData(3600, 0)]
    public void Network_follows_the_age_of_the_last_heartbeat(int ageSeconds, int expected) =>
        Assert.Equal(expected, _s.Score(In(Hb(ageSeconds))).Score(HealthCategory.Network));

    [Theory]
    [InlineData(0, 100)]
    [InlineData(59_999, 100)]
    [InlineData(60_000, 90)]
    [InlineData(-90_000, 90)]
    [InlineData(300_000, 70)]
    public void A_wrong_agent_clock_lowers_the_network_score(int offsetMs, int expected) =>
        Assert.Equal(expected, _s.Score(In(Hb(offsetMs: offsetMs))).Score(HealthCategory.Network));

    [Fact]
    public void A_silent_ATM_is_capped_at_the_silent_ceiling_and_nothing_stale_reads_as_healthy()
    {
        var r = _s.Score(In(Hb(600)));
        Assert.Equal(0, r.Score(HealthCategory.Network));
        Assert.Null(r.Score(HealthCategory.Device));   // no alerts, but we cannot hear the ATM: no evidence of health
        Assert.Null(r.Score(HealthCategory.Cash));
        Assert.Null(r.Score(HealthCategory.Security));
        Assert.Null(r.Score(HealthCategory.Service));
        Assert.Equal(100, r.Score(HealthCategory.Os));   // the OS name does not go stale in minutes
        Assert.Equal(HealthState.Critical, r.State);
        Assert.True(r.Overall <= 40);
        Assert.Contains(r.Reasons, x => x.Contains("silent"));
    }

    [Fact]
    public void A_silent_ATM_still_shows_the_penalties_of_alerts_that_are_active()
    {
        var r = _s.Score(In(Hb(600), alerts: A("Tamper", 5)));
        Assert.Equal(60, r.Score(HealthCategory.Security));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(19, 100)]
    [InlineData(20, 95)]
    [InlineData(200, 80)]
    [InlineData(5000, 60)]
    public void An_agent_backlog_lowers_the_service_score(int buffered, int expected) =>
        Assert.Equal(expected, _s.Score(In(Hb(buffered: buffered))).Score(HealthCategory.Service));

    [Fact]
    public void A_just_restarted_agent_loses_a_few_points_of_service()
    {
        Assert.Equal(95, _s.Score(In(Hb(uptime: 60))).Score(HealthCategory.Service));
        Assert.Equal(100, _s.Score(In(Hb(uptime: 600))).Score(HealthCategory.Service));
    }

    [Fact]
    public void Service_is_left_out_when_the_agent_reports_neither_backlog_nor_uptime()
    {
        var r = _s.Score(In(Hb(buffered: null, uptime: null)));
        Assert.Null(r.Score(HealthCategory.Service));
        Assert.Equal(100, r.Overall);   // left out, so the others are re-weighted, not averaged with zero
    }

    [Theory]
    [InlineData("Windows 7 Embedded", 40)]
    [InlineData("windows xp professional", 40)]
    [InlineData("Windows 10 IoT Enterprise LTSC", 100)]
    [InlineData("Windows 11 IoT", 100)]
    public void An_operating_system_the_vendor_no_longer_patches_scores_low(string os, int expected) =>
        Assert.Equal(expected, _s.Score(In(os: os)).Score(HealthCategory.Os));

    [Fact]
    public void An_unknown_operating_system_is_left_out()
    {
        Assert.Null(_s.Score(In(os: null)).Score(HealthCategory.Os));
        Assert.Null(_s.Score(In(os: "  ")).Score(HealthCategory.Os));
    }

    [Fact]
    public void Cash_and_security_are_left_out_when_the_ATM_has_no_such_device()
    {
        var r = _s.Score(In(cash: false, siu: false));
        Assert.Null(r.Score(HealthCategory.Cash));
        Assert.Null(r.Score(HealthCategory.Security));
        Assert.Equal(100, r.Overall);
    }

    [Fact]
    public void An_alert_in_an_unsupported_category_is_still_counted()
    {
        Assert.Equal(60, _s.Score(In(cash: false, siu: false, alerts: A("Tamper", 5))).Score(HealthCategory.Security));
    }

    [Fact]
    public void A_critical_alert_caps_the_overall_score_into_the_critical_band_whatever_else_is_fine()
    {
        var r = _s.Score(In(alerts: A("Tamper", 5)));
        Assert.Equal(49, r.Overall);
        Assert.Equal(HealthState.Critical, r.State);
        Assert.Contains(r.Reasons, x => x.Contains("cannot be above 49"));
    }

    [Fact]
    public void A_major_alert_caps_the_overall_score_into_the_degraded_band()
    {
        var r = _s.Score(In(alerts: A("CashEmpty", 4)));
        Assert.Equal(79, r.Overall);   // weighted score would be 95
        Assert.Equal(HealthState.Degraded, r.State);
    }

    [Fact]
    public void A_minor_alert_does_not_cap_the_score()
    {
        Assert.Equal(HealthState.Healthy, _s.Score(In(alerts: A("DoorOpen", 3))).State);
    }

    [Fact]
    public void Weights_are_applied_and_a_category_left_out_does_not_count()
    {
        var o = new HealthOptions { Weights = new() { [HealthCategory.Device] = 1, [HealthCategory.Cash] = 3 }, AlertCeiling = [] };
        var r = new HealthScorer(o).Score(In(alerts: A("CashLow", 4)));   // cash 75, device 100: (1*100 + 3*75) / 4 = 81.25
        Assert.Equal(81, r.Overall);   // 81.25 rounded (ceilings switched off here to show the weighting alone)
    }

    [Fact]
    public void A_weight_of_zero_removes_a_category_from_the_overall_score()
    {
        var o = new HealthOptions { Weights = new() { [HealthCategory.Device] = 1, [HealthCategory.Cash] = 0 }, AlertCeiling = [] };
        Assert.Equal(100, new HealthScorer(o).Score(In(alerts: A("CashEmpty", 5))).Overall);
    }

    [Fact]
    public void Scores_are_always_within_zero_and_one_hundred()
    {
        var rnd = new Random(12);
        var types = new[] { "CashEmpty", "CashLow", "PaperOut", "Tamper", "AtmOffline", "Other", "DoorOpen" };
        for (var i = 0; i < 500; i++)
        {
            var alerts = Enumerable.Range(0, rnd.Next(0, 8)).Select(_ => A(types[rnd.Next(types.Length)], (byte)rnd.Next(1, 6))).ToArray();
            var r = _s.Score(In(Hb(rnd.Next(0, 400), rnd.Next(0, 3000), rnd.Next(-500_000, 500_000), rnd.Next(0, 100_000)), alerts: alerts));
            Assert.InRange(r.Overall!.Value, 0, 100);
            Assert.All(r.Scores.Values.Where(v => v is not null), v => Assert.InRange(v!.Value, 0, 100));
        }
    }

    [Fact]
    public void The_same_input_always_gives_the_same_answer()
    {
        var i = In(Hb(70), alerts: [A("CashLow", 3), A("Tamper", 5)]);
        var a = _s.Score(i);
        var b = _s.Score(i);
        Assert.Equal(a.Overall, b.Overall);
        Assert.Equal(a.Reasons, b.Reasons);
    }

    [Theory]
    [InlineData(80, null, HealthState.Healthy)]
    [InlineData(79, null, HealthState.Degraded)]
    [InlineData(50, null, HealthState.Degraded)]
    [InlineData(49, null, HealthState.Critical)]
    [InlineData(0, null, HealthState.Critical)]
    public void Bands_follow_the_phase_2_edges(int score, HealthState? prev, HealthState expected) => Assert.Equal(expected, _s.StateFor(score, prev));

    [Theory]
    [InlineData(80, HealthState.Degraded, HealthState.Degraded)]    // reached the edge but not the margin: stay
    [InlineData(84, HealthState.Degraded, HealthState.Degraded)]
    [InlineData(85, HealthState.Degraded, HealthState.Healthy)]
    [InlineData(50, HealthState.Critical, HealthState.Critical)]
    [InlineData(54, HealthState.Critical, HealthState.Critical)]
    [InlineData(55, HealthState.Critical, HealthState.Degraded)]
    [InlineData(90, HealthState.Critical, HealthState.Healthy)]     // climbs through Degraded to Healthy in one step when the score clears both
    [InlineData(82, HealthState.Critical, HealthState.Degraded)]    // clears Degraded's margin but not Healthy's
    [InlineData(79, HealthState.Healthy, HealthState.Degraded)]     // worse is immediate
    [InlineData(10, HealthState.Healthy, HealthState.Critical)]
    [InlineData(10, HealthState.Unknown, HealthState.Critical)]
    public void A_better_band_needs_a_margin_but_a_worse_band_is_immediate(int score, HealthState prev, HealthState expected) => Assert.Equal(expected, _s.StateFor(score, prev));

    [Fact]
    public void The_previous_state_is_used_when_scoring()
    {
        var o = In(alerts: A("CashEmpty", 4), prev: HealthState.Degraded);
        Assert.Equal(HealthState.Degraded, _s.Score(o).State);
        var clean = In(prev: HealthState.Degraded);
        Assert.Equal(HealthState.Healthy, _s.Score(clean).State);   // 100 clears 85
    }

    [Fact]
    public void Default_options_are_valid_and_bad_ones_are_named()
    {
        Assert.Empty(new HealthOptions().Validate());
        Assert.NotEmpty(new HealthOptions { HealthyFrom = 40 }.Validate());
        Assert.NotEmpty(new HealthOptions { Weights = [] }.Validate());
        Assert.NotEmpty(new HealthOptions { SilentAfter = TimeSpan.FromSeconds(10) }.Validate());
        Assert.NotEmpty(new HealthOptions { RecoveryMargin = 50 }.Validate());
        Assert.NotEmpty(new HealthOptions { SilentCeiling = 150 }.Validate());
    }

    [Fact]
    public void Every_alert_type_Phase_11_seeds_has_a_category()
    {
        var map = new HealthOptions().CategoryByAlertType;
        foreach (var t in new[] { "AtmOffline", "DeviceUnreachable", "CashEmpty", "CashLow", "PaperOut", "PaperLow", "HardwareError", "MechanicalError", "DeviceOutOfService", "Tamper", "SafeOpen", "DoorOpen", "FraudSuspected", "CpuHigh", "MemoryLow", "DiskLow", "DiskCritical", "ServiceStopped", "ApplicationDown", "XfsManagerMissing", "NetworkDown", "PendingReboot", "FirmwareBelowBaseline", "RemoteManagementDown" })
        {
            Assert.True(map.ContainsKey(t), t);
        }
    }
}
