using Atm360.Health;
using Atm360.Health.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Health.Tests;

[Collection("engine")]
public class EngineTests
{
    [SqlFact]
    public async Task A_new_ATM_gets_its_first_score_and_a_history_row()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        var scored = await rig.CycleAsync(rig.Processor());
        Assert.Equal(1, scored);
        var h = Db.Health(atm)!;
        Assert.Equal(100, h.Overall);
        Assert.Equal(1, h.State);
        Assert.All(new[] { h.Device, h.Cash, h.Network, h.Service, h.Os, h.Security }, v => Assert.Equal(100, v));
        Assert.Equal("1.0", h.Algorithm);
        Assert.Equal("[]", h.Reasons);
        Assert.Equal(1, Db.HistoryCount(atm));
    }

    [SqlFact]
    public async Task An_ATM_that_has_never_reported_is_stored_as_unknown_not_healthy()
    {
        var rig = new Rig();
        var atm = rig.Seed(heartbeat: false, os: null);
        await rig.CycleAsync(rig.Processor());
        var h = Db.Health(atm)!;
        Assert.Null(h.Overall);
        Assert.Equal(0, h.State);
        Assert.Null(h.Network);
    }

    [SqlFact]
    public async Task A_silent_ATM_is_critical_and_says_why()
    {
        var rig = new Rig();
        var atm = rig.Seed(heartbeatUtc: DateTime.UtcNow.AddMinutes(-10));
        await rig.CycleAsync(rig.Processor());
        var h = Db.Health(atm)!;
        Assert.Equal(3, h.State);
        Assert.Equal(0, h.Network);
        Assert.Null(h.Device);
        Assert.Contains("silent", h.Reasons);
    }

    [SqlFact]
    public async Task Open_and_acknowledged_alerts_count_but_suppressed_and_resolved_ones_do_not()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        Db.Alert(atm, "CashLow", 3, state: 1);
        Db.Alert(atm, "PaperLow", 2, state: 2);
        Db.Alert(atm, "PaperOut", 4, state: 3);        // suppressed
        Db.Alert(atm, "HardwareError", 5, state: 4);   // resolved
        await rig.CycleAsync(rig.Processor());
        var h = Db.Health(atm)!;
        Assert.Equal(90, h.Cash);
        Assert.Equal(95, h.Device);
        Assert.Equal(1, h.State);
    }

    [SqlFact]
    public async Task A_major_alert_makes_the_ATM_degraded_and_a_critical_one_critical()
    {
        var rig = new Rig();
        var a = rig.Seed();
        var b = rig.Seed();
        Db.Alert(a, "CashEmpty", 4);
        Db.Alert(b, "Tamper", 5);
        await rig.CycleAsync(rig.Processor());
        Assert.Equal(79, Db.Health(a)!.Overall);
        Assert.Equal(2, Db.Health(a)!.State);
        Assert.Equal(49, Db.Health(b)!.Overall);
        Assert.Equal(3, Db.Health(b)!.State);
        Assert.Equal(60, Db.Health(b)!.Security);
    }

    [SqlFact]
    public async Task The_rules_own_base_severity_is_used_so_a_critical_site_does_not_score_lower_for_the_same_fault()
    {
        var rig = new Rig();
        var plain = rig.Seed();
        var uplifted = rig.Seed();
        var rule = Db.RuleWithBase("CashLow", 3);
        Db.Alert(plain, "CashLow", 3, ruleId: rule);
        Db.Alert(uplifted, "CashLow", 5, ruleId: rule);   // the alert itself was uplifted by two for the site
        await rig.CycleAsync(rig.Processor());
        Assert.Equal(90, Db.Health(plain)!.Cash);
        Assert.Equal(90, Db.Health(uplifted)!.Cash);
    }

    [SqlFact]
    public async Task An_ATM_without_a_dispenser_or_sensors_unit_has_those_categories_left_out()
    {
        var rig = new Rig();
        var atm = rig.Seed(dispenser: false, siu: false);
        await rig.CycleAsync(rig.Processor());
        var h = Db.Health(atm)!;
        Assert.Null(h.Cash);
        Assert.Null(h.Security);
        Assert.Equal(100, h.Overall);
    }

    [SqlFact]
    public async Task Backlog_clock_and_operating_system_show_up_in_their_categories()
    {
        var rig = new Rig();
        var atm = rig.Seed(os: "Windows 7 Embedded", buffered: 250, offsetMs: 120_000);
        await rig.CycleAsync(rig.Processor());
        var h = Db.Health(atm)!;
        Assert.Equal(80, h.Service);
        Assert.Equal(90, h.Network);
        Assert.Equal(40, h.Os);
        Assert.Contains("no longer supported", h.Reasons);
    }

    [SqlFact]
    public async Task An_unchanged_score_is_not_rewritten_until_the_refresh_interval_passes()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        var p = rig.Processor();
        await rig.CycleAsync(p);
        var first = Db.Health(atm)!.CalculatedUtc;
        await rig.CycleAsync(p, TimeSpan.FromSeconds(30));
        Assert.Equal(first, Db.Health(atm)!.CalculatedUtc);
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = @t WHERE AtmId = @a", ("@t", rig.Now), ("@a", atm));
        await rig.CycleAsync(p, TimeSpan.FromMinutes(5));
        Assert.True(Db.Health(atm)!.CalculatedUtc > first);
    }

    [SqlFact]
    public async Task History_is_written_on_a_band_change_a_big_move_and_on_schedule_but_not_on_every_cycle()
    {
        var rig = new Rig();
        rig.Options.HistoryInterval = TimeSpan.FromMinutes(15);
        var atm = rig.Seed();
        var p = rig.Processor();
        await rig.CycleAsync(p);
        Assert.Equal(1, Db.HistoryCount(atm));

        await rig.CycleAsync(p, TimeSpan.FromSeconds(30));
        Assert.Equal(1, Db.HistoryCount(atm));   // nothing changed

        Db.Alert(atm, "DoorOpen", 3);            // overall 100 -> 99 (98.5 rounds up): under the 5 point delta
        await rig.CycleAsync(p, TimeSpan.FromSeconds(30));
        Assert.Equal(99, Db.Health(atm)!.Overall);
        Assert.Equal(1, Db.HistoryCount(atm));

        Db.Alert(atm, "CashEmpty", 4);           // band change to Degraded
        await rig.CycleAsync(p, TimeSpan.FromSeconds(30));
        Assert.Equal(2, Db.HistoryCount(atm));

        await rig.CycleAsync(p, TimeSpan.FromMinutes(16));   // quiet, but a trend point is due
        Assert.Equal(3, Db.HistoryCount(atm));
    }

    [SqlFact]
    public async Task A_restarted_service_does_not_write_history_for_ATMs_that_have_not_changed()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        await rig.CycleAsync(rig.Processor());
        Assert.Equal(1, Db.HistoryCount(atm));
        await rig.CycleAsync(rig.Processor(), TimeSpan.FromSeconds(30));   // a new processor, as after a restart or a leader change
        Assert.Equal(1, Db.HistoryCount(atm));
    }

    [SqlFact]
    public async Task A_score_hovering_just_above_a_band_edge_does_not_flap_but_a_clear_recovery_does()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        Db.Alert(atm, "CashEmpty", 4);
        var p = rig.Processor();
        await rig.CycleAsync(p);
        Assert.Equal(2, Db.Health(atm)!.State);   // degraded, 79

        // four minor device alerts and two minor cash alerts: weighted score 84, which is Healthy on the edge alone but inside the recovery margin
        Db.Exec("UPDATE alr.Alerts SET State = 4, ResolvedUtc = SYSUTCDATETIME(), ResolutionReason = N'test' WHERE AtmId = @a", ("@a", atm));
        foreach (var t in new[] { "PaperOut", "HardwareError", "MechanicalError", "DeviceUnreachable" })
        {
            Db.Alert(atm, t, 3);
        }

        foreach (var t in new[] { "CashEmpty", "CashLow" })
        {
            Db.Alert(atm, t, 3);
        }

        await rig.CycleAsync(p);
        var h = Db.Health(atm)!;
        Assert.Equal(84, h.Overall);
        Assert.Equal(2, h.State);   // stays Degraded

        Db.Exec("UPDATE alr.Alerts SET State = 4, ResolvedUtc = SYSUTCDATETIME(), ResolutionReason = N'test' WHERE AtmId = @a", ("@a", atm));
        await rig.CycleAsync(p);
        Assert.Equal(100, Db.Health(atm)!.Overall);
        Assert.Equal(1, Db.Health(atm)!.State);
    }

    [SqlFact]
    public async Task Every_ATM_is_scored_across_pages_and_inactive_ATMs_are_not()
    {
        var rig = new Rig();
        rig.Options.PageSize = 10;
        var ids = Enumerable.Range(0, 25).Select(_ => rig.Seed()).ToList();
        var inactive = rig.Seed(active: false);
        var scored = await rig.CycleAsync(rig.Processor());
        Assert.Equal(25, scored);
        Assert.All(ids, id => Assert.NotNull(Db.Health(id)));
        Assert.Null(Db.Health(inactive));
        var s = rig.Status.Snapshot();
        Assert.Equal(25, s.Healthy);
        Assert.Equal(25, s.AtmsScored);
        Assert.Equal(0, s.Critical + s.Unknown);
    }

    [SqlFact]
    public async Task An_ATM_whose_state_changes_between_cycles_is_updated_in_place_not_duplicated()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        var p = rig.Processor();
        await rig.CycleAsync(p);
        Db.Alert(atm, "Tamper", 5);
        await rig.CycleAsync(p);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.ATMHealth WHERE AtmId = @a", ("@a", atm)));
        Assert.Equal(3, Db.Health(atm)!.State);
    }

    [SqlFact]
    public void Reasons_are_cut_at_a_whole_item_and_always_fit_the_column_as_valid_JSON()
    {
        var many = Enumerable.Range(0, 60).Select(i => $"Reason number {i}: " + new string('x', 80)).ToList();
        var json = HealthStore.ReasonsToJson(many);
        Assert.True(json.Length <= 1000);
        var items = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json)!;
        Assert.NotEmpty(items);
        Assert.Equal(many.Take(items.Count), items);
        Assert.Equal("[]", HealthStore.ReasonsToJson([]));
    }

    [SqlFact]
    public async Task The_running_service_scores_on_its_interval_and_only_one_node_leads()
    {
        var rig = new Rig();
        rig.Options.Interval = TimeSpan.FromSeconds(1);
        rig.Options.RefreshInterval = TimeSpan.FromSeconds(1);
        rig.Options.HistoryInterval = TimeSpan.FromSeconds(1);
        var atm = rig.Seed();
        var real = Microsoft.Extensions.Options.Options.Create(rig.Options);
        var s1 = new HealthStatus();
        var s2 = new HealthStatus();
        HealthProcessor Proc(HealthStatus st) => new(new ScopedStore(TestDb.Worker!, rig.Ids), real, TimeProvider.System, st, NullLogger<HealthProcessor>.Instance);
        var first = new HealthScoringService(TestDb.Worker!, Proc(s1), real, s1, TimeProvider.System, NullLogger<HealthScoringService>.Instance);
        var second = new HealthScoringService(TestDb.Worker!, Proc(s2), real, s2, TimeProvider.System, NullLogger<HealthScoringService>.Instance);
        await first.StartAsync(default);
        try
        {
            await Eventually(() => s1.Snapshot().IsLeader && s1.Snapshot().LastCycleUtc is not null);
            await second.StartAsync(default);
            await Task.Delay(1500);
            Assert.False(s2.Snapshot().IsLeader);
            Assert.Null(s2.Snapshot().LastCycleUtc);
            Assert.NotNull(Db.Health(atm));
        }
        finally
        {
            await second.StopAsync(default);
            await first.StopAsync(default);
        }

        // stopping released the lock: a new connection can take it
        await using var c = new SqlConnection(HealthScoringService.LockConnectionString(TestDb.Worker!));
        await c.OpenAsync();
        Assert.True(await HealthScoringService.TryLockAsync(c, default));
    }

    [SqlFact]
    public async Task The_health_check_reports_a_stuck_leader_and_a_service_that_cannot_run()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var status = new HealthStatus();
        var check = new HealthScoringHealthCheck(status, Microsoft.Extensions.Options.Options.Create(new HealthScoringOptions()), clock);
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, (await check.CheckHealthAsync(new())).Status);   // standby
        status.Update(s => s with { IsLeader = true, LastCycleUtc = clock.GetUtcNow().UtcDateTime });
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, (await check.CheckHealthAsync(new())).Status);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy, (await check.CheckHealthAsync(new())).Status);

        var broken = new HealthStatus();
        broken.Update(s => s with { LastError = "cannot connect" });
        var r = await new HealthScoringHealthCheck(broken, Microsoft.Extensions.Options.Options.Create(new HealthScoringOptions()), clock).CheckHealthAsync(new());
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy, r.Status);
        Assert.Contains("cannot connect", r.Description);
    }

    [Fact]
    public void Options_are_validated_and_the_service_is_off_unless_enabled()
    {
        Assert.Empty(new HealthScoringOptions().Validate());
        Assert.NotEmpty(new HealthScoringOptions { Interval = TimeSpan.Zero }.Validate());
        Assert.NotEmpty(new HealthScoringOptions { RefreshInterval = TimeSpan.FromSeconds(1) }.Validate());
        Assert.NotEmpty(new HealthScoringOptions { PageSize = 1 }.Validate());
        Assert.NotEmpty(new HealthScoringOptions { HistoryMinDelta = 0 }.Validate());

        var services = new ServiceCollection();
        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        Assert.False(services.AddAtm360HealthScoring(off));
        Assert.Empty(services);

        var noConn = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HealthScoring:Enabled"] = "true" }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => { services.AddAtm360HealthScoring(noConn); });
        Assert.Contains("ConnectionStrings:Worker", ex.Message);

        var ok = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HealthScoring:Enabled"] = "true", ["ConnectionStrings:Worker"] = "Server=x" }).Build();
        Assert.True(new ServiceCollection().AddAtm360HealthScoring(ok));
    }

    [RoleFact]
    public void The_API_login_can_read_scores_but_cannot_write_them()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        Assert.Null(Db.ScalarOn<byte?>(TestDb.Api!, "SELECT OverallScore FROM core.ATMHealth WHERE AtmId = @a", ("@a", atm)));   // readable (no row yet)
        Assert.ThrowsAny<SqlException>(() => Db.ScalarOn<int>(TestDb.Api!, "UPDATE core.ATMHealth SET OverallScore = 100 WHERE AtmId = @a", ("@a", atm)));
        Assert.ThrowsAny<SqlException>(() => Db.ScalarOn<int>(TestDb.Api!, "INSERT core.ATMHealthHistory (CalculatedUtc, AtmId, HealthState, AlgorithmVersion) VALUES (SYSUTCDATETIME(), @a, 1, '1.0')", ("@a", atm)));
    }

    [RoleFact]
    public async Task The_worker_login_alone_is_enough_to_score()
    {
        var rig = new Rig();
        var atm = rig.Seed();
        Db.Alert(atm, "CashLow", 3);
        await rig.CycleAsync(rig.Processor());   // the rig's processor connects as ATM360_TEST_WORKER_SQL
        Assert.Equal(90, Db.Health(atm)!.Cash);
        Assert.ThrowsAny<SqlException>(() => Db.ScalarOn<int>(TestDb.Worker!, "DELETE alr.Alerts WHERE AtmId = @a", ("@a", atm)));   // and it still cannot erase alerts
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition(), "The condition did not become true within 10 s.");
    }
}

[CollectionDefinition("engine", DisableParallelization = true)]
public sealed class EngineCollection;
