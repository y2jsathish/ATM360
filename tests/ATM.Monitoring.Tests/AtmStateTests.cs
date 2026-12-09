using Atm360.Devices;
using Atm360.Monitoring;

namespace MonitoringTests;

public class AtmStateTests
{
    private sealed class Window(bool on) : IMaintenanceWindowProvider
    {
        public bool IsInMaintenance(string atmId, DateTimeOffset at) => on;
    }

    private static (DeviceStateCache Cache, AtmStateAggregator Agg) Setup(bool maintenance = false)
    {
        var options = new MonitoringOptions();
        var cache = S.Cache();
        cache.Register(S.Desc("cdm", DeviceClass.CashDispenser));
        cache.Register(S.Desc("card", DeviceClass.CardReader));
        cache.Register(S.Desc("ptr", DeviceClass.ReceiptPrinter));
        cache.Register(S.Desc("siu", DeviceClass.Siu));
        return (cache, new AtmStateAggregator(options, new Window(maintenance)));
    }

    private static void AllHealthy(DeviceStateCache c)
    {
        c.ApplyStatus("cdm", S.Cdm(units: [S.Unit(1, 20, CashState.Ok)]));
        c.ApplyStatus("card", S.Card());
        c.ApplyStatus("ptr", S.Printer());
        c.ApplyStatus("siu", S.Siu());
    }

    private static AtmOperationalSummary Compute((DeviceStateCache Cache, AtmStateAggregator Agg) s) =>
        s.Agg.Compute("ATM1", s.Cache.GetByAtm("ATM1"), S.T0);

    [Fact]
    public void Everything_healthy_is_in_service()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        var r = Compute(s);
        Assert.Equal(OperationalState.InService, r.State);
        Assert.Empty(r.Reasons);
        Assert.False(r.IsStale);
        Assert.Equal(4, r.DeviceCount);
    }

    [Fact]
    public void No_status_from_any_device_is_unknown()
    {
        var s = Setup();
        var r = Compute(s);
        Assert.Equal(OperationalState.Unknown, r.State);
        Assert.Equal(OperationalReasonCode.AwaitingFirstStatus, r.Reasons[0].Code);
    }

    [Fact]
    public void A_critical_device_that_has_not_reported_prevents_claiming_in_service()
    {
        var s = Setup();
        s.Cache.ApplyStatus("card", S.Card());
        s.Cache.ApplyStatus("ptr", S.Printer());
        var r = Compute(s);
        Assert.Equal(OperationalState.Unknown, r.State);
        Assert.Contains(r.Reasons, x => x.DeviceId == "cdm");
    }

    [Theory]
    [InlineData(DeviceState.HardwareError)]
    [InlineData(DeviceState.Offline)]
    [InlineData(DeviceState.PoweredOff)]
    [InlineData(DeviceState.NoDevice)]
    public void A_critical_device_that_is_down_makes_the_atm_out_of_service(DeviceState state)
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("cdm", S.Cdm(state, [S.Unit(1, 20, CashState.Ok)], at: S.T0.AddSeconds(1)));
        var r = Compute(s);
        Assert.Equal(OperationalState.OutOfService, r.State);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.CriticalDeviceDown && x.DeviceId == "cdm");
    }

    [Fact]
    public void The_card_reader_down_is_out_of_service_by_default_but_not_when_removed_from_the_critical_set()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("card", S.Card(DeviceState.HardwareError, S.T0.AddSeconds(1)));
        Assert.Equal(OperationalState.OutOfService, Compute(s).State);

        var options = new MonitoringOptions();
        options.CriticalDeviceClasses.Remove(DeviceClass.CardReader);
        var relaxed = new AtmStateAggregator(options).Compute("ATM1", s.Cache.GetByAtm("ATM1"), S.T0);
        Assert.Equal(OperationalState.Degraded, relaxed.State);
    }

    [Fact]
    public void A_dispenser_that_is_online_but_has_nothing_to_dispense_is_out_of_service_for_that_reason()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("cdm", S.Cdm(units: [S.Unit(1, 20, CashState.Empty), S.Unit(2, 50, CashState.Empty)], at: S.T0.AddSeconds(1)));
        var r = Compute(s);
        Assert.Equal(OperationalState.OutOfService, r.State);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.CannotDispense);
    }

    [Fact]
    public void One_empty_denomination_with_another_available_is_degraded_not_out_of_service()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("cdm", S.Cdm(units: [S.Unit(1, 20, CashState.Empty), S.Unit(2, 50, CashState.Ok)], at: S.T0.AddSeconds(1), signals: DeviceSignal.CashEmpty));
        var r = Compute(s);
        Assert.Equal(OperationalState.Degraded, r.State);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.CashLowOrEmpty);
    }

    [Fact]
    public void Tamper_is_always_out_of_service_outside_a_maintenance_window()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("siu", S.Siu(DeviceState.Online, S.T0.AddSeconds(1), DeviceSignal.Tamper));
        var r = Compute(s);
        Assert.Equal(OperationalState.OutOfService, r.State);
        Assert.True(r.TamperActive);
    }

    [Fact]
    public void Maintenance_window_wins_but_tamper_is_still_flagged()
    {
        var s = Setup(maintenance: true);
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("cdm", S.Cdm(DeviceState.HardwareError, [S.Unit(1, 20, CashState.Ok)], at: S.T0.AddSeconds(1)));
        s.Cache.ApplyStatus("siu", S.Siu(DeviceState.Online, S.T0.AddSeconds(1), DeviceSignal.Tamper));
        var r = Compute(s);
        Assert.Equal(OperationalState.Maintenance, r.State);
        Assert.True(r.TamperActive);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.TamperActive);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.InMaintenanceWindow);
    }

    [Theory]
    [InlineData(DeviceSignal.PaperLow)]
    [InlineData(DeviceSignal.PaperOut)]
    [InlineData(DeviceSignal.TonerLow)]
    [InlineData(DeviceSignal.MediaJam)]
    public void A_non_critical_device_problem_degrades_but_does_not_stop_the_atm(DeviceSignal signal)
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("ptr", new PrinterStatus { DeviceClass = DeviceClass.ReceiptPrinter, State = DeviceState.Online, Vendor = VendorType.NCR, ObservedUtc = S.T0.AddSeconds(1), Signals = [signal] });
        Assert.Equal(OperationalState.Degraded, Compute(s).State);
    }

    [Fact]
    public void A_non_critical_device_down_is_degraded()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("ptr", S.Printer(DeviceState.HardwareError));
        s.Cache.ApplyStatus("ptr", new PrinterStatus { DeviceClass = DeviceClass.ReceiptPrinter, State = DeviceState.HardwareError, Vendor = VendorType.NCR, ObservedUtc = S.T0.AddSeconds(2) });
        var r = Compute(s);
        Assert.Equal(OperationalState.Degraded, r.State);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.DeviceError && x.DeviceId == "ptr");
    }

    [Theory]
    [InlineData(DeviceSignal.CabinetDoorOpen)]
    [InlineData(DeviceSignal.SafeDoorOpen)]
    public void Open_doors_degrade(DeviceSignal signal)
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("siu", S.Siu(DeviceState.Online, S.T0.AddSeconds(1), signal));
        var r = Compute(s);
        Assert.Equal(OperationalState.Degraded, r.State);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.DoorOrSafeOpen);
    }

    [Fact]
    public void A_stale_atm_keeps_its_last_known_state_but_is_flagged_and_never_looks_healthy()
    {
        var time = new ManualTime(S.T0);
        var cache = S.Cache(time, _ => TimeSpan.FromSeconds(30));
        cache.Register(S.Desc("cdm", DeviceClass.CashDispenser));
        cache.ApplyStatus("cdm", S.Cdm(units: [S.Unit(1, 20, CashState.Ok)]));
        time.Advance(TimeSpan.FromMinutes(5));
        cache.Sweep();

        var r = new AtmStateAggregator(new MonitoringOptions()).Compute("ATM1", cache.GetByAtm("ATM1"), time.GetUtcNow());

        Assert.True(r.IsStale);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.DeviceUnreachable);
        Assert.NotEqual(OperationalState.InService, r.State);
    }

    [Fact]
    public void Fraud_is_reported_as_a_reason()
    {
        var s = Setup();
        AllHealthy(s.Cache);
        s.Cache.ApplyStatus("card", S.Card(DeviceState.FraudAttempt, S.T0.AddSeconds(1)));
        var r = Compute(s);
        Assert.Contains(r.Reasons, x => x.Code == OperationalReasonCode.FraudSuspected);
    }

    [Fact]
    public void Tracker_follows_device_changes_publishes_transitions_and_cleans_up_on_removal()
    {
        var cache = S.Cache();
        using var tracker = new AtmStateTracker(cache, new AtmStateAggregator(new MonitoringOptions()));
        var seen = new Collector<AtmStateChange>();
        tracker.Changes.Subscribe(seen);

        cache.Register(S.Desc("cdm", DeviceClass.CashDispenser));
        cache.ApplyStatus("cdm", S.Cdm(units: [S.Unit(1, 20, CashState.Ok)]));
        cache.ApplyStatus("cdm", S.Cdm(DeviceState.HardwareError, [S.Unit(1, 20, CashState.Ok)], at: S.T0.AddSeconds(1)));
        cache.ApplyStatus("cdm", S.Cdm(DeviceState.Online, [S.Unit(1, 20, CashState.Ok)], at: S.T0.AddSeconds(2)));

        Assert.Equal([OperationalState.Unknown, OperationalState.InService, OperationalState.OutOfService, OperationalState.InService], seen.Items.Select(c => c.Current.State));
        Assert.True(tracker.TryGet("ATM1", out var current));
        Assert.Equal(OperationalState.InService, current.State);

        cache.Remove("cdm");
        Assert.False(tracker.TryGet("ATM1", out _));
        Assert.Empty(tracker.GetAll());
    }

    [Fact]
    public void Tracker_recompute_notices_a_maintenance_window_that_starts_without_any_device_event()
    {
        var provider = new Toggle();
        var cache = S.Cache();
        using var tracker = new AtmStateTracker(cache, new AtmStateAggregator(new MonitoringOptions(), provider));
        cache.Register(S.Desc("cdm", DeviceClass.CashDispenser));
        cache.ApplyStatus("cdm", S.Cdm(units: [S.Unit(1, 20, CashState.Ok)]));
        Assert.True(tracker.TryGet("ATM1", out var before));
        Assert.Equal(OperationalState.InService, before.State);

        provider.On = true;
        tracker.RecomputeAll();

        Assert.True(tracker.TryGet("ATM1", out var after));
        Assert.Equal(OperationalState.Maintenance, after.State);
    }

    private sealed class Toggle : IMaintenanceWindowProvider
    {
        public bool On { get; set; }

        public bool IsInMaintenance(string atmId, DateTimeOffset at) => On;
    }
}
