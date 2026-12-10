using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Atm360.XfsSimulator;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ATM360.XfsSimulator.Tests;

public class FleetTests
{
    private static ManualClock Clock() => new(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public void The_same_spec_and_seed_give_the_same_fleet()
    {
        var spec = new FleetSpec { Count = 200, Seed = 42 };
        var a = FleetGenerator.Generate(spec, Clock());
        var b = FleetGenerator.Generate(spec, Clock());
        Assert.Equal(a.Select(x => (x.TerminalId, x.Vendor, x.Region, Devices: string.Join(",", x.Devices.Select(d => d.DeviceId)))), b.Select(x => (x.TerminalId, x.Vendor, x.Region, Devices: string.Join(",", x.Devices.Select(d => d.DeviceId)))));
        Assert.NotEqual(a.Select(x => x.Vendor), FleetGenerator.Generate(spec with { Seed = 43 }, Clock()).Select(x => x.Vendor));
    }

    [Fact]
    public void Terminal_ids_are_unique_short_and_prefixed_and_all_five_vendors_appear()
    {
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 1000, Prefix = "LAB" }, Clock());
        Assert.Equal(1000, fleet.Select(a => a.TerminalId).Distinct().Count());
        Assert.All(fleet, a => Assert.True(a.TerminalId.StartsWith("LAB", StringComparison.Ordinal) && a.TerminalId.Length <= 32));
        var byVendor = fleet.GroupBy(a => a.Vendor).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(5, byVendor.Count);
        Assert.All(byVendor.Values, n => Assert.InRange(n, 140, 260));   // 200 expected each
    }

    [Fact]
    public void Every_atm_has_the_core_devices_and_a_share_have_recyclers_and_unmonitored_devices()
    {
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 500 }, Clock());
        foreach (var a in fleet)
        {
            foreach (var c in new[] { DeviceClass.CardReader, DeviceClass.ReceiptPrinter, DeviceClass.PinPad, DeviceClass.Siu })
            {
                Assert.Contains(a.Devices, d => d.Class == c && d.Monitored);
            }

            Assert.Single(a.Devices, d => d.Class is DeviceClass.CashDispenser or DeviceClass.CashRecycler);
        }

        var recyclers = fleet.Count(a => a.Devices.Any(d => d.Class == DeviceClass.CashRecycler));
        Assert.InRange(recyclers, 100, 200);
        var extras = fleet.Count(a => a.Devices.Any(d => !d.Monitored));
        Assert.InRange(extras, 60, 140);
        Assert.All(fleet.Where(a => a.Devices.Any(d => !d.Monitored)), a => Assert.Equal(["BarcodeReader", "Camera", "Deposit"], a.Devices.Where(d => !d.Monitored).Select(d => d.Kind)));
    }

    [Fact]
    public void A_new_fleet_is_healthy_and_silent()
    {
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 50 }, Clock());
        Assert.All(fleet, a =>
        {
            Assert.Equal(OperationalState.InService, a.Operational);
            Assert.Equal(0, a.PendingCount);
            Assert.Empty(a.ActiveFaults);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100_001)]
    public void An_unreasonable_fleet_size_is_refused(int n) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FleetGenerator.Generate(new FleetSpec { Count = n }, Clock()));

    [Fact]
    public void Provisioning_sql_lists_every_terminal_only_monitored_devices_and_is_rerunnable()
    {
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 20, Prefix = "PRV" }, Clock());
        var sql = Provisioning.Script(fleet);
        Assert.All(fleet, a => Assert.Contains(a.TerminalId, sql, StringComparison.Ordinal));
        Assert.DoesNotContain("BCR1", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("password", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cleanup_sql_refuses_a_short_or_dangerous_prefix()
    {
        Assert.Throws<ArgumentException>(() => Provisioning.Cleanup("S"));
        Assert.Throws<ArgumentException>(() => Provisioning.Cleanup("A'; DROP TABLE core.ATM;--"));
        Assert.Contains("LIKE N'LAB%'", Provisioning.Cleanup("LAB"), StringComparison.Ordinal);
    }
}

public class FaultTests
{
    private static (SimAtm Atm, ManualClock Clock) One(bool recycler = false)
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
        var spec = new FleetSpec { Count = 1, RecyclerShare = recycler ? 1 : 0, UnmonitoredDevicesShare = 0 };
        return (FleetGenerator.Generate(spec, clock)[0], clock);
    }

    public static TheoryData<SimFault, string, OperationalState> Expectations => new()
    {
        { SimFault.CashLow, "CashLow", OperationalState.Degraded },
        { SimFault.CashEmpty, "CashEmpty", OperationalState.Degraded },
        { SimFault.CassetteRemoved, "MechanicalError", OperationalState.Degraded },
        { SimFault.PrinterPaperLow, "PaperLow", OperationalState.Degraded },
        { SimFault.PrinterPaperOut, "PaperOut", OperationalState.Degraded },
        { SimFault.PrinterJam, "MechanicalError", OperationalState.Degraded },
        { SimFault.CardJam, "MechanicalError", OperationalState.Degraded },
        { SimFault.SafeDoorOpen, "SafeOpen", OperationalState.Degraded },
        { SimFault.CabinetDoorOpen, "DoorOpen", OperationalState.Degraded },
        { SimFault.UpsPowerFailure, "Warning", OperationalState.Degraded },
        { SimFault.HighTemperature, "Warning", OperationalState.Degraded },
        { SimFault.Tamper, "Tamper", OperationalState.OutOfService },
        { SimFault.XfsManagerUnavailable, "Unreachable", OperationalState.Degraded },
    };

    [Theory]
    [MemberData(nameof(Expectations))]
    public void Each_device_fault_raises_the_condition_the_agents_evaluator_gives_it_and_clearing_restores_service(SimFault fault, string condition, OperationalState state)
    {
        var (atm, _) = One();
        atm.Inject(fault);
        Assert.Contains(condition, atm.ExpectedConditions().Values.SelectMany(x => x));
        Assert.Equal(state, atm.Operational);
        atm.Clear(fault);
        Assert.Empty(atm.ExpectedConditions().Values.SelectMany(x => x));
        Assert.Equal(OperationalState.InService, atm.Operational);
        Assert.Empty(atm.ActiveFaults);
    }

    [Fact]
    public void Faults_work_on_a_recycler_too()
    {
        var (atm, _) = One(recycler: true);
        atm.Inject(SimFault.CashEmpty);
        Assert.Contains("CashEmpty", atm.ExpectedConditions()["CRS1"]);
    }

    [Fact]
    public void Two_faults_sharing_a_condition_do_not_clear_each_other()
    {
        var (atm, _) = One();
        atm.Inject(SimFault.UpsPowerFailure);
        atm.Inject(SimFault.HighTemperature);
        atm.Clear(SimFault.UpsPowerFailure);
        Assert.Contains("Warning", atm.ExpectedConditions()["SIU1"]);
        atm.Clear(SimFault.HighTemperature);
        Assert.DoesNotContain("Warning", atm.ExpectedConditions()["SIU1"]);
    }

    [Fact]
    public void Injecting_on_a_device_the_atm_lacks_is_an_error_not_a_silent_no_op()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1, RecyclerShare = 0 }, clock)[0];
        Assert.Throws<InvalidOperationException>(() => atm.Inject(SimFault.PrinterJam, DeviceClass.CashRecycler));
    }

    [Fact]
    public void Network_failure_keeps_the_atm_working_but_silent_and_power_loss_stops_it()
    {
        var (atm, _) = One();
        atm.Inject(SimFault.NetworkFailure);
        Assert.Null(atm.CashReport());
        Assert.Null(atm.NextHeartbeat());
        atm.Inject(SimFault.CashLow);
        Assert.Empty(atm.TakeBatch(100, out _));
        Assert.True(atm.PendingCount > 0);
        atm.Clear(SimFault.NetworkFailure);
        Assert.NotNull(atm.NextHeartbeat());
        Assert.NotEmpty(atm.TakeBatch(100, out _));

        atm.Inject(SimFault.PowerLoss);
        Assert.Null(atm.NextHeartbeat());
        atm.Clear(SimFault.PowerLoss);
        Assert.NotNull(atm.NextHeartbeat());
    }
}

public class EventVocabularyTests
{
    private static SimAtm Busy(ManualClock clock)
    {
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1, UnmonitoredDevicesShare = 0 }, clock)[0];
        foreach (var f in new[] { SimFault.CashLow, SimFault.PrinterJam, SimFault.Tamper, SimFault.XfsManagerUnavailable })
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            atm.Inject(f);
        }

        clock.Advance(TimeSpan.FromSeconds(10));
        atm.Clear(SimFault.Tamper);
        return atm;
    }

    private static List<IngestEventDto> Events(SimAtm a)
    {
        var all = new List<IngestEventDto>();
        while (a.TakeBatch(1000, out _) is { Count: > 0 } b)
        {
            all.AddRange(b);
            a.Acknowledge(b.Count);
        }

        return all;
    }

    [Fact]
    public void Events_use_the_agents_names_classes_and_severity_scale()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var events = Events(Busy(clock));
        Assert.NotEmpty(events);
        var known = new[] { EventTypes.ConditionRaised, EventTypes.ConditionCleared, EventTypes.LinkChanged, EventTypes.DeviceStatusChanged, EventTypes.AtmStateChanged };
        Assert.All(events, e =>
        {
            Assert.Contains(e.EventType, known);
            Assert.Equal((int)EventClass.Agent, e.EventClass);
            Assert.InRange(e.Severity, 1, 5);
            if (e.DeviceClass is not null)
            {
                Assert.True(Enum.TryParse<DeviceClass>(e.DeviceClass, out _), e.DeviceClass);
            }

            if (e.EventType is EventTypes.ConditionRaised or EventTypes.ConditionCleared)
            {
                Assert.True(Enum.TryParse<MonitoredCondition>(e.Attributes!["condition"], out _));
            }

            if (e.EventType == EventTypes.AtmStateChanged)
            {
                Assert.True(Enum.TryParse<OperationalState>(e.Attributes!["current"], out _));
                Assert.Null(e.DeviceId);
            }
        });
    }

    [Fact]
    public void Sequences_increase_by_one_ids_are_unique_and_a_rerun_reproduces_them()
    {
        var c1 = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var c2 = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var a = Events(Busy(c1));
        var b = Events(Busy(c2));
        Assert.Equal(Enumerable.Range(1, a.Count).Select(i => (long)i), a.Select(e => e.Sequence));
        Assert.Equal(a.Count, a.Select(e => e.EventId).Distinct().Count());
        Assert.Equal(a.Select(e => e.EventId), b.Select(e => e.EventId));
    }

    [Fact]
    public void A_fault_raises_a_condition_event_with_the_device_state_and_the_atm_state_change_follows()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1 }, clock)[0];
        atm.Inject(SimFault.Tamper);
        var ev = Events(atm);
        var raised = Assert.Single(ev, e => e.EventType == EventTypes.ConditionRaised);
        Assert.Equal("SIU1", raised.DeviceId);
        Assert.Equal("Tamper", raised.Attributes!["condition"]);
        Assert.Equal((int)DeviceState.Online, raised.DeviceState);
        var state = Assert.Single(ev, e => e.EventType == EventTypes.AtmStateChanged);
        Assert.Equal("OutOfService", state.Attributes!["current"]);
        Assert.True(ev.IndexOf(raised) < ev.IndexOf(state));
    }

    [Fact]
    public void Events_buffered_during_an_outage_are_marked_replay_when_finally_sent()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1 }, clock)[0];
        atm.Inject(SimFault.NetworkFailure);
        atm.Inject(SimFault.CashLow);
        clock.Advance(TimeSpan.FromMinutes(10));
        atm.Clear(SimFault.NetworkFailure);
        var batch = atm.TakeBatch(100, out var replay);
        Assert.True(replay);
        Assert.All(batch, e => Assert.True(e.IsReplay));
    }
}

public class CashTests
{
    private static SimAtm Atm() => FleetGenerator.Generate(new FleetSpec { Count = 1, RecyclerShare = 0, UnmonitoredDevicesShare = 0 }, new ManualClock(DateTimeOffset.UtcNow))[0];

    [Fact]
    public void Dispensing_draws_cassettes_down_and_the_conditions_follow_the_counts()
    {
        var atm = Atm();
        Assert.Equal(1400, atm.Dispense(1400));
        Assert.Contains("CashLow", atm.ExpectedConditions()["CDM1"]);
        Assert.Equal(OperationalState.Degraded, atm.Operational);
        atm.Dispense(5000);
        Assert.Contains("CashEmpty", atm.ExpectedConditions()["CDM1"]);
        atm.Replenish();
        Assert.Empty(atm.ExpectedConditions()["CDM1"]);
        Assert.Equal(OperationalState.InService, atm.Operational);
    }

    [Fact]
    public void Dispensing_never_goes_below_zero_and_returns_what_it_could_give()
    {
        var atm = Atm();
        var all = atm.Devices.First(d => d.Cassettes.Count > 0).Cassettes.Where(c => c.Type == CassetteType.Dispense).Sum(c => c.Count);
        Assert.Equal(all, atm.Dispense(all + 10_000));
        Assert.All(atm.Devices.SelectMany(d => d.Cassettes), c => Assert.True(c.Count >= 0));
    }

    [Fact]
    public void A_removed_cassette_is_reported_missing_and_put_back_by_replenish()
    {
        var atm = Atm();
        atm.Inject(SimFault.CassetteRemoved);
        var report = atm.CashReport()!;
        Assert.Contains(report.Units, u => u.CashState == (int)CashState.Missing);
        atm.Replenish();
        Assert.DoesNotContain(atm.CashReport()!.Units, u => u.CashState == (int)CashState.Missing);
    }

    [Fact]
    public void The_cash_report_matches_the_simulated_cassettes()
    {
        var atm = Atm();
        var r = atm.CashReport()!;
        Assert.Equal(atm.TerminalId, r.TerminalId);
        Assert.Equal(4, r.Units.Count);   // 3 dispense + reject
        Assert.All(r.Units, u => Assert.InRange(u.Count, 0, u.Capacity));
        Assert.Equal(3, r.Units.Count(u => u.CassetteType == (int)CassetteType.Dispense));
    }
}

public class ScenarioTests
{
    [Fact]
    public void The_catalogue_covers_every_scenario_in_the_brief()
    {
        var names = Scenarios.BuiltIn.Select(s => s.Name).ToHashSet();
        foreach (var n in new[] { "cash-low", "cash-empty", "cassette-removed", "printer-low", "printer-empty", "printer-jam", "card-jam", "safe-door-open", "ups-power-failure", "high-temperature", "tamper", "xfs-manager-unavailable", "network-failure" })
        {
            Assert.Contains(n, names);
        }

        Assert.Equal(names.Count, Scenarios.BuiltIn.Count);
    }

    [Fact]
    public async Task Every_built_in_scenario_passes_all_its_checkpoints()
    {
        foreach (var sc in Scenarios.BuiltIn)
        {
            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var atm = FleetGenerator.Generate(new FleetSpec { Count = 1, UnmonitoredDevicesShare = 0 }, clock)[0];
            var report = await ScenarioRunner.RunAsync(atm, sc, clock);
            Assert.True(report.Passed, $"{sc.Name}: " + string.Join("; ", report.Checkpoints.Where(c => !c.Passed).Select(c => $"{c.Label}: {c.Detail}")));
            Assert.NotEmpty(report.Checkpoints);
        }
    }

    [Fact]
    public async Task The_network_scenario_replays_what_it_buffered_and_the_power_scenario_goes_silent()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1 }, clock)[0];
        var seen = new List<IngestEventDto>();
        var heartbeatsWhileDark = 0;
        await ScenarioRunner.RunAsync(atm, Scenarios.Find("network-failure"), clock, a =>
        {
            var batch = a.TakeBatch(1000, out _);
            seen.AddRange(batch);
            a.Acknowledge(batch.Count);
            return Task.CompletedTask;
        });
        Assert.Contains(seen, e => e.IsReplay);

        var atm2 = FleetGenerator.Generate(new FleetSpec { Count = 1 }, clock)[0];
        await ScenarioRunner.RunAsync(atm2, Scenarios.Find("ups-power-failure"), clock, a =>
        {
            if (a.PoweredOff && a.NextHeartbeat() is not null)
            {
                heartbeatsWhileDark++;
            }

            return Task.CompletedTask;
        });
        Assert.Equal(0, heartbeatsWhileDark);
    }

    [Fact]
    public async Task A_scenario_whose_expectation_is_wrong_fails_rather_than_passing_quietly()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1 }, clock)[0];
        var bad = new Scenario("bad", "x", [new(TimeSpan.FromMinutes(1), ScenarioAction.Inject, SimFault.CashLow)], [new(TimeSpan.FromMinutes(2), "wrong", OperationalState.InService, [])]);
        var r = await ScenarioRunner.RunAsync(atm, bad, clock);
        Assert.False(r.Passed);
        Assert.Contains("expected InService", r.Checkpoints[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_scenario_name_is_an_error()
    {
        Assert.Throws<KeyNotFoundException>(() => Scenarios.Find("nope"));
    }
}

public class RunnerTests
{
    private sealed class Flaky(IIngestTransport inner, int failFirst) : IIngestTransport
    {
        private int _left = failFirst;

        public Task<IngestEventsResult?> SendEventsAsync(string t, IReadOnlyList<IngestEventDto> e, CancellationToken ct) =>
            Interlocked.Decrement(ref _left) >= 0 ? Task.FromResult<IngestEventsResult?>(null) : inner.SendEventsAsync(t, e, ct);

        public Task<bool> SendHeartbeatAsync(HeartbeatRequest h, CancellationToken ct) => inner.SendHeartbeatAsync(h, ct);

        public Task<bool> SendCashAsync(CashLevelReportRequest r, CancellationToken ct) => inner.SendCashAsync(r, ct);
    }

    [Fact]
    public async Task A_failed_batch_stays_buffered_and_is_delivered_next_round()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var atm = FleetGenerator.Generate(new FleetSpec { Count = 1 }, clock)[0];
        atm.Inject(SimFault.CashLow);
        var m = new RunMetrics();
        var t = new Flaky(new NullTransport(), 1);
        await AtmPump.PumpAsync(atm, t, m);
        Assert.True(atm.PendingCount > 0);
        Assert.Equal(1, m.Snapshot().EventBatchFailures);
        await AtmPump.PumpAsync(atm, t, m);
        Assert.Equal(0, atm.PendingCount);
        Assert.True(m.Snapshot().EventsAccepted > 0);
    }

    [Fact]
    public async Task A_chaos_run_is_reproducible_and_clears_what_it_injects()
    {
        async Task<(MetricsSnapshot, int)> Run()
        {
            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var fleet = FleetGenerator.Generate(new FleetSpec { Count = 100, Seed = 5 }, clock);
            var m = new RunMetrics();
            await FleetRunner.RunAsync(fleet, new NullTransport(), m, new FleetRunOptions(TimeSpan.FromMinutes(1), 30, Chaos: new ChaosOptions(2, 3, 9)), clock);
            return (m.Snapshot(), fleet.Count(a => a.ActiveFaults.Count > 0));
        }

        var (a, _) = await Run();
        var (b, _) = await Run();
        Assert.True(a.EventsSent > 100);
        Assert.Equal(a.EventsSent, b.EventsSent);
        Assert.Equal(a.EventsAccepted, a.EventsSent);
        Assert.Equal(0, a.EventBatchFailures);
    }

    [Fact]
    public void Latency_percentiles_are_exact_nearest_rank()
    {
        var m = new RunMetrics();
        for (var i = 1; i <= 100; i++)
        {
            m.Latency(i);
        }

        var s = m.Snapshot();
        Assert.Equal(50, s.P50Ms);
        Assert.Equal(95, s.P95Ms);
        Assert.Equal(99, s.P99Ms);
        Assert.Equal(100, s.MaxMs);
    }
}

public class SimulatorApiTests(WebApplicationFactory<SimulatorProgram> factory) : IClassFixture<WebApplicationFactory<SimulatorProgram>>
{
    private HttpClient Client() => factory.CreateClient();

    [Fact]
    public async Task Generate_list_inject_clear_and_read_back_over_rest()
    {
        var c = Client();
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync("/sim/fleet", new { count = 25, seed = 3 })).StatusCode);
        var list = await c.GetFromJsonAsync<JsonElement>("/sim/atms?take=500");
        Assert.Equal(25, list.GetArrayLength());
        var t = list[0].GetProperty("terminalId").GetString()!;

        var injected = await c.PostAsJsonAsync($"/sim/atms/{t}/faults", new { fault = "CashEmpty" });
        Assert.Equal(HttpStatusCode.OK, injected.StatusCode);
        var detail = await c.GetFromJsonAsync<JsonElement>($"/sim/atms/{t}");
        Assert.Equal("Degraded", detail.GetProperty("operational").GetString());

        Assert.Equal(HttpStatusCode.OK, (await c.DeleteAsync($"/sim/atms/{t}/faults/CashEmpty")).StatusCode);
        Assert.Equal("InService", (await c.GetFromJsonAsync<JsonElement>($"/sim/atms/{t}")).GetProperty("operational").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/sim/atms/NOPE")).StatusCode);
    }

    [Fact]
    public async Task A_fault_the_atm_cannot_have_is_a_conflict_and_bad_input_is_a_400()
    {
        var c = Client();
        await c.PostAsJsonAsync("/sim/fleet", new { count = 5, seed = 3 });
        var t = (await c.GetFromJsonAsync<JsonElement>("/sim/atms"))[0].GetProperty("terminalId").GetString()!;
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync($"/sim/atms/{t}/faults", new { fault = "PrinterJam", device = "CashRecycler" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/sim/fleet", new { count = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/sim/atms/{t}/dispense", new { notes = 0 })).StatusCode);
    }

    [Fact]
    public async Task A_scenario_runs_through_the_api_and_reports_its_checkpoints()
    {
        var c = Client();
        await c.PostAsJsonAsync("/sim/fleet", new { count = 3, seed = 3 });
        var t = (await c.GetFromJsonAsync<JsonElement>("/sim/atms"))[0].GetProperty("terminalId").GetString()!;
        var r = await c.PostAsync($"/sim/scenarios/cash-low/run?terminalId={t}&speed=10000", null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("passed").GetBoolean(), body.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsync($"/sim/scenarios/nope/run?terminalId={t}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync($"/sim/scenarios/cash-low/run?terminalId={t}&speed=0", null)).StatusCode);
    }

    [Fact]
    public async Task A_run_starts_reports_metrics_and_stops_and_a_second_start_is_refused()
    {
        var c = Client();
        await c.PostAsJsonAsync("/sim/fleet", new { count = 10, seed = 3 });
        Assert.Equal(HttpStatusCode.Accepted, (await c.PostAsJsonAsync("/sim/run", new { rounds = 1000, intervalSeconds = 0.1, chaosFaultsPerAtmPerHour = 600 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/sim/run", new { rounds = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/sim/fleet", new { count = 5 })).StatusCode);
        await Task.Delay(700);
        var s = await c.GetFromJsonAsync<JsonElement>("/sim/status");
        Assert.True(s.GetProperty("dryRun").GetBoolean());
        Assert.True(s.GetProperty("metrics").GetProperty("heartbeats").GetInt64() > 0);
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/sim/stop", null)).StatusCode);
        Assert.False((await c.GetFromJsonAsync<JsonElement>("/sim/status")).GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task The_dashboard_and_the_provisioning_script_are_served()
    {
        var c = Client();
        var html = await c.GetStringAsync("/");
        Assert.Contains("ATM360 XFS simulator", html, StringComparison.Ordinal);
        await c.PostAsJsonAsync("/sim/fleet", new { count = 2, seed = 1 });
        Assert.Contains("OPENJSON", await c.GetStringAsync("/sim/provision.sql"), StringComparison.Ordinal);
    }
}
