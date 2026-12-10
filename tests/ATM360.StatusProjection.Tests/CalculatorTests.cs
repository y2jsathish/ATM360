using Atm360.StatusProjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ATM360.StatusProjection.Tests;

public class CalculatorTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static StatusProjectionOptions Opts(Action<StatusProjectionOptions>? tweak = null)
    {
        var o = new StatusProjectionOptions();
        tweak?.Invoke(o);
        return o;
    }

    private static (DeviceStateCalculator Dev, AtmStateCalculator Atm) Make(StatusProjectionOptions? o = null)
    {
        var opt = Options.Create(o ?? Opts());
        var dev = new DeviceStateCalculator(opt);
        return (dev, new AtmStateCalculator(dev, opt));
    }

    private static DeviceFact Dev(int id, byte cls, string name, byte state = 1, byte alarm = 1, string[]? conditions = null, bool? tamper = null, int ageMinutes = 1) =>
        new(id, cls, name, state, alarm, conditions ?? [], tamper, Now.AddMinutes(-ageMinutes));

    private static AtmFacts Atm(IEnumerable<DeviceFact>? devices = null, int heartbeatAgeSeconds = 10, Action<AtmFactsBuilder>? tweak = null)
    {
        var b = new AtmFactsBuilder { Devices = [.. devices ?? []], HeartbeatAgeSeconds = heartbeatAgeSeconds };
        tweak?.Invoke(b);
        return new AtmFacts
        {
            AtmId = 1, TerminalId = "T1", Region = "R", VendorType = 1, NowUtc = Now,
            LastHeartbeatUtc = b.HeartbeatAgeSeconds is null ? null : Now.AddSeconds(-b.HeartbeatAgeSeconds.Value),
            Devices = b.Devices, Cash = b.Cash, Alerts = b.Alerts, AgentReported = b.AgentReported, AgentReportedReason = b.AgentReportedReason,
            MaintenanceStartUtc = b.MaintenanceStart, MaintenanceEndUtc = b.MaintenanceEnd,
        };
    }

    private sealed class AtmFactsBuilder
    {
        public List<DeviceFact> Devices { get; set; } = [];

        public int? HeartbeatAgeSeconds { get; set; }

        public List<CashFact> Cash { get; set; } = [];

        public AlertFact? Alerts { get; set; }

        public Operational? AgentReported { get; set; }

        public string? AgentReportedReason { get; set; }

        public DateTime? MaintenanceStart { get; set; }

        public DateTime? MaintenanceEnd { get; set; }
    }

    private static readonly DeviceFact[] Healthy =
    [
        Dev(1, DeviceClasses.CardReader, "IDC"), Dev(2, DeviceClasses.CashDispenser, "CDM"), Dev(3, DeviceClasses.ReceiptPrinter, "PTR"), Dev(4, DeviceClasses.Siu, "SIU", tamper: false),
    ];

    // ---- device state machine

    [Theory]
    [InlineData(1, DeviceVerdict.Ok)]
    [InlineData(7, DeviceVerdict.Ok)]
    [InlineData(2, DeviceVerdict.Failed)]
    [InlineData(3, DeviceVerdict.Failed)]
    [InlineData(4, DeviceVerdict.Failed)]
    [InlineData(5, DeviceVerdict.Failed)]
    [InlineData(8, DeviceVerdict.Failed)]
    [InlineData(6, DeviceVerdict.Warning)]
    [InlineData(9, DeviceVerdict.Warning)]
    [InlineData(0, DeviceVerdict.Unknown)]
    public void Device_state_maps_to_a_verdict(byte state, DeviceVerdict expected)
    {
        var (dev, _) = Make();
        Assert.Equal(expected, dev.Calculate(Dev(1, 2, "CDM", state), Now).Verdict);
    }

    [Fact]
    public void An_open_condition_is_a_warning_and_out_of_service_is_a_failure()
    {
        var (dev, _) = Make();
        Assert.Equal(DeviceVerdict.Warning, dev.Calculate(Dev(1, 4, "PTR", conditions: ["PaperLow"]), Now).Verdict);
        Assert.Equal(DeviceVerdict.Failed, dev.Calculate(Dev(1, 2, "CDM", conditions: ["OutOfService"]), Now).Verdict);
        Assert.Equal(DeviceVerdict.Warning, dev.Calculate(Dev(1, 4, "PTR", alarm: 2), Now).Verdict);
        Assert.Equal(DeviceVerdict.Ok, dev.Calculate(Dev(1, 4, "PTR", conditions: ["Online"]), Now).Verdict);
    }

    [Fact]
    public void A_device_that_never_reported_is_unknown_not_ok()
    {
        var (dev, _) = Make();
        var r = dev.Calculate(new DeviceFact(1, 2, "CDM", 0, 0, [], null, null), Now);
        Assert.Equal(DeviceVerdict.Unknown, r.Verdict);
    }

    [Fact]
    public void An_old_status_is_flagged_stale_but_keeps_its_verdict()
    {
        var (dev, _) = Make();
        var r = dev.Calculate(Dev(1, 2, "CDM", state: 5, ageMinutes: 90), Now);
        Assert.True(r.IsStale);
        Assert.Equal(DeviceVerdict.Failed, r.Verdict);
    }

    // ---- connectivity / heartbeat expiry

    [Theory]
    [InlineData(null, Connectivity.Unknown)]
    [InlineData(30, Connectivity.Connected)]
    [InlineData(120, Connectivity.Connected)]
    [InlineData(121, Connectivity.Silent)]
    [InlineData(300, Connectivity.Silent)]
    [InlineData(301, Connectivity.Disconnected)]
    [InlineData(-5, Connectivity.Connected)]
    public void Heartbeat_age_decides_connectivity(int? ageSeconds, Connectivity expected)
    {
        var (_, atm) = Make();
        Assert.Equal(expected, atm.Calculate(Atm(Healthy, heartbeatAgeSeconds: ageSeconds ?? 0, tweak: b => b.HeartbeatAgeSeconds = ageSeconds)).Connectivity);
    }

    [Fact]
    public void A_heartbeat_older_than_five_minutes_means_the_atm_is_offline()
    {
        var (_, atm) = Make();
        Assert.Equal(Connectivity.Disconnected, atm.Calculate(Atm(Healthy, 6 * 60)).Connectivity);
    }

    // ---- operational state machine

    [Fact]
    public void All_devices_fine_is_in_service()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm(Healthy));
        Assert.Equal((Connectivity.Connected, Operational.InService), (r.Connectivity, r.Operational));
    }

    [Fact]
    public void A_dispenser_offline_degrades_the_atm_under_the_tiered_policy()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm([Healthy[0], Dev(2, 2, "CDM", state: 2), Healthy[2], Healthy[3]]));
        Assert.Equal(Operational.Degraded, r.Operational);
        Assert.Contains("CDM Offline", r.Reason);
    }

    [Fact]
    public void Two_critical_devices_offline_is_out_of_service()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm([Dev(1, 1, "IDC", state: 2), Dev(2, 2, "CDM", state: 5), Healthy[2]]));
        Assert.Equal(Operational.OutOfService, r.Operational);
        Assert.Contains("IDC", r.Reason);
        Assert.Contains("CDM", r.Reason);
    }

    [Fact]
    public void The_phase_two_policy_makes_any_critical_failure_out_of_service()
    {
        var (_, atm) = Make(Opts(o => o.Policy = CriticalDevicePolicy.AnyFailureIsOutOfService));
        Assert.Equal(Operational.OutOfService, atm.Calculate(Atm([Healthy[0], Dev(2, 2, "CDM", state: 2)])).Operational);
    }

    [Fact]
    public void The_out_of_service_threshold_is_configurable()
    {
        var (_, atm) = Make(Opts(o => o.OutOfServiceAtCriticalFailures = 3));
        var devices = new[] { Dev(1, 1, "IDC", state: 2), Dev(2, 2, "CDM", state: 5), Dev(3, 3, "CRM", state: 2) };
        Assert.Equal(Operational.OutOfService, atm.Calculate(Atm(devices)).Operational);
        Assert.Equal(Operational.Degraded, atm.Calculate(Atm(devices.Take(2))).Operational);
    }

    [Fact]
    public void A_non_critical_failure_only_degrades()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm([Healthy[0], Healthy[1], Dev(3, 4, "PTR", state: 2), Healthy[3]]));
        Assert.Equal(Operational.Degraded, r.Operational);
    }

    [Fact]
    public void A_warning_degrades_and_names_the_device()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm([Healthy[0], Healthy[1], Dev(3, 4, "PTR", conditions: ["PaperLow"]), Healthy[3]]));
        Assert.Equal(Operational.Degraded, r.Operational);
        Assert.Contains("PTR PaperLow", r.Reason);
    }

    [Fact]
    public void A_dispenser_with_no_usable_cash_counts_as_a_critical_failure()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm(Healthy, tweak: b => b.Cash = [new CashFact(2, 3, 1), new CashFact(2, 6, 1)]));
        Assert.Equal(Operational.Degraded, r.Operational);
        Assert.Contains("cannot dispense", r.Reason);
    }

    [Fact]
    public void One_usable_cassette_keeps_the_dispenser_in_service()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm(Healthy, tweak: b => b.Cash = [new CashFact(2, 3, 1), new CashFact(2, 1, 1)]));
        Assert.Equal(Operational.InService, r.Operational);
    }

    [Fact]
    public void A_major_alert_degrades_an_otherwise_healthy_atm_and_a_minor_one_does_not()
    {
        var (_, atm) = Make();
        Assert.Equal(Operational.Degraded, atm.Calculate(Atm(Healthy, tweak: b => b.Alerts = new AlertFact(4, 2))).Operational);
        Assert.Equal(Operational.InService, atm.Calculate(Atm(Healthy, tweak: b => b.Alerts = new AlertFact(3, 5))).Operational);
    }

    [Fact]
    public void Tamper_is_out_of_service_even_in_a_maintenance_window()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm([Healthy[0], Dev(4, 6, "SIU", conditions: ["Tamper"], tamper: true)], tweak: b => { b.MaintenanceStart = Now.AddMinutes(-5); b.MaintenanceEnd = Now.AddMinutes(30); }));
        Assert.Equal(Operational.OutOfService, r.Operational);
        Assert.StartsWith("TamperActive", r.Reason);
    }

    [Fact]
    public void A_maintenance_window_shows_maintenance_and_ends_without_an_event()
    {
        var (_, atm) = Make();
        Assert.Equal(Operational.Maintenance, atm.Calculate(Atm(Healthy, tweak: b => { b.MaintenanceStart = Now.AddMinutes(-5); b.MaintenanceEnd = Now.AddMinutes(30); })).Operational);
        Assert.Equal(Operational.InService, atm.Calculate(Atm(Healthy, tweak: b => { b.MaintenanceStart = Now.AddMinutes(-60); b.MaintenanceEnd = Now.AddMinutes(-1); })).Operational);
    }

    [Fact]
    public void A_silent_atm_keeps_its_last_known_state_flagged_stale()
    {
        var (_, atm) = Make();
        var r = atm.Calculate(Atm([Healthy[0], Dev(2, 2, "CDM", state: 2), Healthy[2]], heartbeatAgeSeconds: 7200));
        Assert.Equal(Connectivity.Disconnected, r.Connectivity);
        Assert.Equal(Operational.Degraded, r.Operational);
        Assert.True(r.IsStale);
        Assert.EndsWith("[stale]", r.Reason);
    }

    [Fact]
    public void Recovery_returns_to_in_service_when_the_device_comes_back()
    {
        var (_, atm) = Make();
        Assert.Equal(Operational.Degraded, atm.Calculate(Atm([Healthy[0], Dev(2, 2, "CDM", state: 2)])).Operational);
        Assert.Equal(Operational.InService, atm.Calculate(Atm([Healthy[0], Dev(2, 2, "CDM", state: 1)])).Operational);
    }

    [Fact]
    public void With_no_device_data_the_agents_conclusion_is_used_and_otherwise_unknown()
    {
        var (_, atm) = Make();
        var fromAgent = atm.Calculate(Atm([], tweak: b => { b.AgentReported = Operational.OutOfService; b.AgentReportedReason = "CriticalDeviceDown: x"; }));
        Assert.Equal((Operational.OutOfService, "CriticalDeviceDown: x"), (fromAgent.Operational, fromAgent.Reason));
        Assert.Equal(Operational.Unknown, atm.Calculate(Atm([])).Operational);
        Assert.Equal(Operational.Unknown, atm.Calculate(Atm([new DeviceFact(1, 2, "CDM", 0, 0, [], null, null)])).Operational);
    }

    [Fact]
    public void All_devices_unknown_is_unknown_not_in_service()
    {
        var (_, atm) = Make();
        Assert.Equal(Operational.Unknown, atm.Calculate(Atm([Dev(1, 2, "CDM", state: 0)])).Operational);
    }

    [Fact]
    public void The_reason_never_exceeds_the_column_size()
    {
        var (_, atm) = Make();
        var many = Enumerable.Range(1, 40).Select(i => Dev(i, 4, "A very long printer logical name " + i, conditions: ["PaperLow", "TonerLow"])).ToList();
        Assert.True(atm.Calculate(Atm(many)).Reason!.Length <= 200);
    }

    // ---- options and registration

    [Fact]
    public void Default_options_are_valid_and_bad_ones_are_listed()
    {
        Assert.Empty(new StatusProjectionOptions().Validate());
        var bad = new StatusProjectionOptions { SilentAfter = TimeSpan.FromMinutes(10), DisconnectedAfter = TimeSpan.FromMinutes(5), PageSize = 1, CriticalDeviceClasses = [] };
        Assert.True(bad.Validate().Count >= 3);
    }

    private static IConfiguration Config(params (string K, string V)[] kv) => new ConfigurationBuilder().AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.K, x.V))).Build();

    [Fact]
    public void Disabled_registers_nothing_and_enabled_needs_a_worker_connection_string()
    {
        Assert.False(new ServiceCollection().AddAtm360StatusProjection(Config()));
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAtm360StatusProjection(Config(("StatusProjection:Enabled", "true"))));
        Assert.Contains("ConnectionStrings:Worker", ex.Message);
        Assert.True(new ServiceCollection().AddAtm360StatusProjection(Config(("StatusProjection:Enabled", "true"), ("ConnectionStrings:Worker", "Server=x;Database=y"))));
    }

    [Fact]
    public void The_engine_refuses_to_run_next_to_the_phase_16_sweep()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAtm360StatusProjection(
            Config(("StatusProjection:Enabled", "true"), ("StatusDerivation:Enabled", "true"), ("ConnectionStrings:Worker", "Server=x;Database=y"))));
        Assert.Contains("StatusDerivation", ex.Message);
    }
}
