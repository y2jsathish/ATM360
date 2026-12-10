using System.Net;
using Atm360.Api.Contracts;

namespace Atm360.Api.Tests;

public class AnalyticsTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static CashUnitReportDto Unit(int count, string device = "CashDispenser", int unit = 1, int cls = 2, int capacity = 2000, int low = 100, string? cur = "AED") =>
        new(cls, device, unit, 1, cur, 100, count, capacity, low, capacity, 1);

    private static Task<HttpResponseMessage> Post(HttpClient c, string terminal, DateTimeOffset at, params CashUnitReportDto[] units) =>
        c.PostJsonAsync("/api/v1/ingest/cash", new CashLevelReportRequest { TerminalId = terminal, ObservedUtc = at, Units = [.. units] });

    private static int Cassette(Db.SeededAtm a, int unit = 1) => Db.Scalar<int>("SELECT c.CassetteId FROM core.CashCassette c JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId WHERE d.AtmId = @a AND d.LogicalName = N'CashDispenser' AND c.UnitNumber = @u", ("@a", a.AtmId), ("@u", unit));

    /// <summary>The seed writes the cassette "now"; a report older than that is ignored by design, so tests that report earlier moments age the seed first.</summary>
    private static void Age(Db.SeededAtm a) => Db.Exec("UPDATE core.CashCassette SET ObservedUtc = DATEADD(DAY, -1, SYSUTCDATETIME()) WHERE CassetteId = @c", ("@c", Cassette(a)));

    private static int History(int cassette) => Db.Scalar<int>("SELECT COUNT(*) FROM core.CashLevelHistory WHERE CassetteId = @c", ("@c", cassette));

    /// <summary>Hourly history for <paramref name="hours"/> hours ending now, losing <paramref name="perHour"/> notes an hour from a full cassette; the cassette ends at the last level.</summary>
    private static void Deplete(Db.SeededAtm a, double perHour, int hours = 72, int capacity = 2000)
    {
        var c = Cassette(a);
        Db.Exec("DELETE core.CashLevelHistory WHERE CassetteId = @c", ("@c", c));
        Db.Exec("""
            INSERT core.CashLevelHistory (ObservedUtc, CassetteId, AtmId, NoteCount, Capacity, CashState, Replenished)
            SELECT DATEADD(HOUR, value - @h, SYSUTCDATETIME()), @c, @a, CAST(@cap - @r * value AS INT), @cap, 1, IIF(value = 0, 1, 0) FROM GENERATE_SERIES(0, @h)
            """, ("@h", hours), ("@c", c), ("@a", a.AtmId), ("@cap", capacity), ("@r", perHour));
        Db.Exec("UPDATE core.CashCassette SET NoteCount = @n, Capacity = @cap, HighThreshold = @cap WHERE CassetteId = @c", ("@n", (int)(capacity - perHour * hours)), ("@cap", capacity), ("@c", c));
    }

    private static void Alert(Db.SeededAtm a, string type, int severity, double startHoursAgo, double? endHoursAgo, bool device = true) =>
        Db.Exec("""
            INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc, ResolvedUtc, ResolutionReason)
            VALUES (@a, @d, @t, N'Test', @s, IIF(@e IS NULL, 1, 4), DATEADD(SECOND, -@st, SYSUTCDATETIME()), DATEADD(SECOND, -ISNULL(CAST(@e AS INT), @st), SYSUTCDATETIME()),
                    IIF(@e IS NULL, NULL, DATEADD(SECOND, -CAST(@e AS INT), SYSUTCDATETIME())), IIF(@e IS NULL, NULL, N'test'))
            """, ("@a", a.AtmId), ("@d", device ? a.DispenserId : null), ("@t", type), ("@s", severity), ("@st", (int)(startHoursAgo * 3600)), ("@e", endHoursAgo is null ? null : (int)(endHoursAgo.Value * 3600)));

    private HttpClient Op(string region) => f.ClientFor("olivia", ["Operator"], [region]);

    // ----------------------------------------------------------------------------------------------- ingest

    [SqlFact]
    public async Task A_cash_report_updates_the_cassette_and_writes_history_thinly()
    {
        var atm = Db.SeedAtm(Db.Unique("C"));
        var agent = f.AgentClient(atm.TerminalId);
        Age(atm);
        var c = Cassette(atm);
        var t = DateTimeOffset.UtcNow.AddMinutes(-30);
        var r = await Post(agent, atm.TerminalId, t, Unit(190), Unit(500, "CashDispenser", 2));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var res = await r.ReadAsync<CashLevelReportResult>();
        Assert.Equal((2, 0), (res.Accepted, res.Skipped));
        Assert.Equal(190, Db.Scalar<int>("SELECT NoteCount FROM core.CashCassette WHERE CassetteId = @c", ("@c", c)));
        Assert.Equal(2, Db.Scalar<int>("SELECT COUNT(*) FROM core.CashCassette cc JOIN core.ATMDevice d ON d.DeviceId = cc.DeviceId WHERE d.AtmId = @a", ("@a", atm.AtmId)));   // the second unit was created
        var before = History(c);

        await Post(agent, atm.TerminalId, t.AddMinutes(2), Unit(185));    // changed, but only 2 minutes after the last point: no new row
        Assert.Equal(before, History(c));
        Assert.Equal(185, Db.Scalar<int>("SELECT NoteCount FROM core.CashCassette WHERE CassetteId = @c", ("@c", c)));   // the current state still follows
        await Post(agent, atm.TerminalId, t.AddMinutes(15), Unit(170));   // changed and past 10 minutes: a point
        Assert.Equal(before + 1, History(c));
        await Post(agent, atm.TerminalId, t.AddMinutes(20), Unit(170));   // unchanged: no point
        Assert.Equal(before + 1, History(c));
        await Post(agent, atm.TerminalId, t.AddMinutes(25), Unit(900));   // +730 notes: a replenishment, recorded at once
        Assert.Equal(before + 2, History(c));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.CashLevelHistory WHERE CassetteId = @c AND Replenished = 1", ("@c", c)));
    }

    [SqlFact]
    public async Task An_older_report_does_not_overwrite_a_newer_one_and_bad_units_are_refused_or_skipped()
    {
        var atm = Db.SeedAtm(Db.Unique("C"));
        var agent = f.AgentClient(atm.TerminalId);
        Age(atm);
        var c = Cassette(atm);
        var now = DateTimeOffset.UtcNow;
        await Post(agent, atm.TerminalId, now.AddMinutes(-5), Unit(300));
        await Post(agent, atm.TerminalId, now.AddMinutes(-20), Unit(999));
        Assert.Equal(300, Db.Scalar<int>("SELECT NoteCount FROM core.CashCassette WHERE CassetteId = @c", ("@c", c)));

        var skipped = await (await Post(agent, atm.TerminalId, now, Unit(5, "Printer", 1, cls: 4))).ReadAsync<CashLevelReportResult>();   // a printer has no cash
        Assert.Equal((0, 1), (skipped.Accepted, skipped.Skipped));

        foreach (var bad in new[] { Unit(-1), Unit(5, capacity: 0), Unit(5, cur: "dirham"), Unit(5, device: ""), Unit(5, cls: 99) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(agent, atm.TerminalId, now, bad)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(agent, atm.TerminalId, now)).StatusCode);                                         // no units
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(agent, atm.TerminalId, now, Unit(1), Unit(2))).StatusCode);                        // the same unit twice
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(agent, atm.TerminalId, now.AddDays(-400), Unit(1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(f.AgentClient("SOMEONE-ELSE"), atm.TerminalId, now, Unit(1))).StatusCode);
        var ghost = Db.Unique("G");
        Assert.Equal(HttpStatusCode.NotFound, (await Post(f.AgentClient(ghost), ghost, now, Unit(1))).StatusCode);
    }

    // ----------------------------------------------------------------------------------------------- forecasts

    [SqlFact]
    public async Task The_forecast_for_an_atm_follows_its_recorded_withdrawals_and_is_scoped()
    {
        var region = Db.Unique("F");
        var atm = Db.SeedAtm(region);
        Deplete(atm, 10);                                                              // 72 hours at 10 an hour: 1280 left
        var r = await Op(region).GetAsync($"/api/v1/atms/{atm.TerminalId}/forecast");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var dto = await r.ReadAsync<AtmForecastDto>();
        var cass = Assert.Single(dto.Cassettes);
        Assert.Equal("Forecast", cass.Status);
        Assert.InRange(cass.NotesPerHour!.Value, 8.5, 11.5);
        var expectedLow = DateTimeOffset.UtcNow.AddHours((1280 - 100) / 10.0);
        Assert.InRange((cass.LowAt!.Value - expectedLow).TotalHours, -6, 6);
        Assert.True(cass.EmptyAt > cass.LowAt);
        Assert.NotNull(cass.Advice);
        Assert.InRange(cass.Advice!.NotesPerDay, 200, 280);

        Assert.Equal(HttpStatusCode.NotFound, (await Op("OTHER").GetAsync($"/api/v1/atms/{atm.TerminalId}/forecast")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync($"/api/v1/atms/{atm.TerminalId}/forecast")).StatusCode);
    }

    [SqlFact]
    public async Task A_cassette_with_no_history_says_insufficient_data_and_never_invents_a_date()
    {
        var region = Db.Unique("F");
        var atm = Db.SeedAtm(region);
        Db.Exec("DELETE core.CashLevelHistory WHERE CassetteId = @c", ("@c", Cassette(atm)));
        var cass = Assert.Single((await (await Op(region).GetAsync($"/api/v1/atms/{atm.TerminalId}/forecast")).ReadAsync<AtmForecastDto>()).Cassettes);
        Assert.Equal("InsufficientData", cass.Status);
        Assert.Null(cass.LowAt);
        Assert.Null(cass.EmptyAt);
        Assert.Equal("None", cass.Confidence);
    }

    [SqlFact]
    public async Task The_cash_outlook_lists_only_cassettes_that_will_be_low_within_the_horizon_soonest_first()
    {
        var region = Db.Unique("O");
        var fast = Db.SeedAtm(region);
        var medium = Db.SeedAtm(region);
        var slow = Db.SeedAtm(region);
        Deplete(fast, 20);                                 // 2000 - 1440 = 560 left, low in about 23 hours
        Deplete(medium, 12);                               // 1136 left, low in about 86 hours
        Deplete(slow, 2);                                  // 1856 left, low in about 880 hours
        var o24 = await (await Op(region).GetAsync("/api/v1/analytics/cash-outlook?hours=24")).ReadAsync<CashOutlookDto>();
        Assert.Equal([fast.TerminalId], o24.Items.Select(i => i.TerminalId));
        var o120 = await (await Op(region).GetAsync("/api/v1/analytics/cash-outlook?hours=120")).ReadAsync<CashOutlookDto>();
        Assert.Equal([fast.TerminalId, medium.TerminalId], o120.Items.Select(i => i.TerminalId));
        Assert.Equal(3, o120.CassettesEvaluated);
        Assert.False(o120.Truncated);
        Assert.Empty((await (await Op("OTHER").GetAsync("/api/v1/analytics/cash-outlook?hours=120")).ReadAsync<CashOutlookDto>()).Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await Op(region).GetAsync("/api/v1/analytics/cash-outlook?hours=0")).StatusCode);
    }

    [SqlFact]
    public async Task An_already_low_cassette_is_in_the_outlook_before_any_forecast()
    {
        var region = Db.Unique("O");
        var atm = Db.SeedAtm(region);
        Db.Exec("DELETE core.CashLevelHistory WHERE CassetteId = @c", ("@c", Cassette(atm)));
        Db.Exec("UPDATE core.CashCassette SET NoteCount = 40 WHERE CassetteId = @c", ("@c", Cassette(atm)));
        Db.Exec("INSERT core.CashLevelHistory (ObservedUtc, CassetteId, AtmId, NoteCount, Capacity, CashState, Replenished) VALUES (SYSUTCDATETIME(), @c, @a, 40, 2000, 3, 0)", ("@c", Cassette(atm)), ("@a", atm.AtmId));
        var item = Assert.Single((await (await Op(region).GetAsync("/api/v1/analytics/cash-outlook?hours=1")).ReadAsync<CashOutlookDto>()).Items);
        Assert.Equal("AlreadyLow", item.Status);
    }

    [SqlFact]
    public async Task Paper_is_predicted_from_how_long_rolls_lasted()
    {
        var region = Db.Unique("P");
        var atm = Db.SeedAtm(region);
        foreach (var daysAgo in new[] { 40, 30, 20, 10 })
        {
            Alert(atm, "PaperLow", 2, daysAgo * 24, (daysAgo * 24) - 3);
        }

        var dto = await (await Op(region).GetAsync($"/api/v1/atms/{atm.TerminalId}/forecast")).ReadAsync<AtmForecastDto>();
        Assert.Equal("Forecast", dto.Paper.Status);
        Assert.Equal(10, dto.Paper.MedianDaysBetween);
        Assert.InRange((dto.Paper.NextLowAt!.Value - DateTimeOffset.UtcNow).TotalHours, -2, 2);   // 10 days after the last one, which was 10 days ago: due now
    }

    // ----------------------------------------------------------------------------------------------- reliability and faults

    [SqlFact]
    public async Task Reliability_is_computed_from_alerts_with_mttr_mtbf_and_availability()
    {
        var region = Db.Unique("R");
        var a = Db.SeedAtm(region);
        var b = Db.SeedAtm(region);
        Alert(a, "AtmOffline", 4, 48, 24, device: false);     // 24 hours offline
        Alert(a, "HardwareError", 4, 100, 98);                 // a 2-hour failure
        Alert(b, "HardwareError", 2, 100, 98);                 // a warning: not a failure
        var r = await (await Op(region).GetAsync("/api/v1/analytics/reliability?days=10&groupBy=region")).ReadAsync<ReliabilityDto>();
        Assert.Equal(2, r.Overall.Atms);
        Assert.Equal(2, r.Overall.Failures);
        Assert.Equal(24 * 60, r.Overall.DowntimeMinutes);
        Assert.InRange(r.Overall.AvailabilityPercent!.Value, 100 * (1 - 24.0 / (2 * 240)) - 0.3, 100 * (1 - 24.0 / (2 * 240)) + 0.3);
        Assert.InRange(r.Overall.MttrMinutes!.Value, 13 * 60 - 1, (13 * 60) + 1);   // (24 h + 2 h) / 2
        Assert.Single(r.Groups);
        Assert.Equal(region, r.Groups[0].Group);

        var byAtm = await (await Op(region).GetAsync("/api/v1/analytics/reliability?days=10&groupBy=atm")).ReadAsync<ReliabilityDto>();
        Assert.Equal(a.TerminalId, byAtm.Groups[0].Group);      // the ATM with the outage is the least available
        Assert.Equal(HttpStatusCode.BadRequest, (await Op(region).GetAsync("/api/v1/analytics/reliability?days=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Op(region).GetAsync("/api/v1/analytics/reliability?groupBy=moon")).StatusCode);
        Assert.Equal(0, (await (await Op("OTHER").GetAsync("/api/v1/analytics/reliability?days=10")).ReadAsync<ReliabilityDto>()).Overall.Atms);
    }

    [SqlFact]
    public async Task An_open_failure_is_counted_but_kept_out_of_mttr()
    {
        var region = Db.Unique("R");
        var a = Db.SeedAtm(region);
        Alert(a, "MechanicalError", 4, 5, null);
        var r = await (await Op(region).GetAsync("/api/v1/analytics/reliability?days=10")).ReadAsync<ReliabilityDto>();
        Assert.Equal((1, 1), (r.Overall.Failures, r.Overall.OpenFailures));
        Assert.Null(r.Overall.MttrMinutes);
        Assert.Contains("still open", r.Notes);
    }

    [SqlFact]
    public async Task Recurring_faults_are_found_per_atm_and_device_and_scoped()
    {
        var region = Db.Unique("Q");
        var a = Db.SeedAtm(region);
        var b = Db.SeedAtm(region);
        foreach (var h in new[] { 24 * 20, 24 * 12, 24 * 6, 24 * 3, 24 })
        {
            Alert(a, "MechanicalError", 4, h, h - 2);
        }

        Alert(b, "MechanicalError", 4, 48, 46);
        var resp = await Op(region).GetAsync("/api/v1/analytics/recurring-faults");
        Assert.True(resp.StatusCode == HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var r = await resp.ReadAsync<RecurringFaultsDto>();
        var item = Assert.Single(r.Items);
        Assert.Equal((a.TerminalId, "MechanicalError", 5, "CashDispenser"), (item.TerminalId, item.AlertType, item.Count, item.Device));
        Assert.Equal("Accelerating", item.Trend);
        Assert.Equal(120, item.MeanRepairMinutes);
        Assert.Equal(HttpStatusCode.BadRequest, (await Op(region).GetAsync("/api/v1/analytics/recurring-faults?min=1")).StatusCode);
        Assert.Empty((await (await Op("OTHER").GetAsync("/api/v1/analytics/recurring-faults")).ReadAsync<RecurringFaultsDto>()).Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await Op(region).GetAsync("/api/v1/analytics/recurring-faults?limit=0")).StatusCode);
    }

    [SqlFact]
    public async Task The_forecast_carries_a_risk_score_with_its_reasons()
    {
        var region = Db.Unique("K");
        var a = Db.SeedAtm(region);
        foreach (var h in new[] { 24 * 5, 24 * 3, 24 })
        {
            Alert(a, "MechanicalError", 4, h, h - 1);
        }

        Alert(a, "HardwareError", 5, 2, null);
        var dto = await (await Op(region).GetAsync($"/api/v1/atms/{a.TerminalId}/forecast")).ReadAsync<AtmForecastDto>();
        Assert.True(dto.Risk.Score >= 75, dto.Risk.Score.ToString());
        Assert.Equal("Critical", dto.Risk.Band);
        Assert.NotEmpty(dto.Risk.Reasons);
        var quiet = Db.SeedAtm(region);
        Assert.Equal(0, (await (await Op(region).GetAsync($"/api/v1/atms/{quiet.TerminalId}/forecast")).ReadAsync<AtmForecastDto>()).Risk.Score);
    }

    // ----------------------------------------------------------------------------------------------- capacity

    [SqlFact]
    public async Task Capacity_planning_sums_demand_by_region_and_flags_undersized_cassettes()
    {
        var region = Db.Unique("Z");
        var heavy = Db.SeedAtm(region);
        var light = Db.SeedAtm(region);
        Deplete(heavy, 30, hours: 48, capacity: 2000);      // 720 a day: a full cassette lasts 2.6 days
        Deplete(light, 3, hours: 48, capacity: 2000);       // 72 a day
        var plan = await (await Op(region).GetAsync("/api/v1/analytics/capacity")).ReadAsync<CapacityPlanDto>();
        Assert.Equal(2, plan.CassettesEvaluated);
        var g = Assert.Single(plan.DemandByRegion);
        Assert.Equal(region, g.Region);
        Assert.InRange(g.NotesPerDay, 700, 880);
        var under = Assert.Single(plan.Undersized);
        Assert.Equal(heavy.TerminalId, under.TerminalId);
        Assert.True(under.Advice.Undersized);
        Assert.Contains("larger cassette", under.Advice.Advice);
        Assert.Empty((await (await Op("OTHER").GetAsync("/api/v1/analytics/capacity")).ReadAsync<CapacityPlanDto>()).DemandByRegion);
    }
}
