using Atm360.Devices;
using Atm360.Devices.Vendors;
using Atm360.Monitoring;
using Atm360.Xfs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MonitoringTests;

public class ServiceTests
{
    private static DeviceMonitoringService Build(IDeviceFactory factory, MonitoringOptions? options = null, IDeviceInventory? inventory = null)
    {
        options ??= FastOptions.Create();
        var cache = new DeviceStateCache(new DeviceHealthCalculator(), options.StaleAfterFor);
        var tracker = new AtmStateTracker(cache, new AtmStateAggregator(options));
        return new DeviceMonitoringService(factory, cache, tracker, inventory ?? new OptionsDeviceInventory(Options.Create(options)), Options.Create(options));
    }

    private static DeviceStateEntry Entry(DeviceMonitoringService s, string id)
    {
        s.States.TryGet(id, out var e);
        return e;
    }

    [Fact]
    public async Task A_device_is_polled_repeatedly_and_its_state_reaches_the_cache()
    {
        var factory = FakeFactory.Healthy(_ => S.Card());
        await using var _ = new Stop();
        var service = Build(factory);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));

        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads >= 3));
        var e = Entry(service, "card");
        Assert.Equal(DeviceLinkState.Connected, e.Link);
        Assert.Equal(HealthState.Healthy, e.HealthState);
        Assert.Equal(1, factory.Creates);
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Duplicate_devices_are_refused_and_unknown_removals_return_false()
    {
        var service = Build(FakeFactory.Healthy(_ => S.Card()));
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader)));
        Assert.False(await service.RemoveDeviceAsync("nope"));
        Assert.False(service.RequestRefresh("nope"));
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Removing_a_device_stops_polling_disposes_it_and_drops_its_state()
    {
        var factory = FakeFactory.Healthy(_ => S.Card());
        var service = Build(factory);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads >= 1));

        Assert.True(await service.RemoveDeviceAsync("card"));

        Assert.True(factory.Devices[0].Disposed);
        var reads = factory.Devices[0].Reads;
        await Task.Delay(100);
        Assert.Equal(reads, factory.Devices[0].Reads);
        Assert.False(service.States.TryGet("card", out _));
    }

    [Fact]
    public async Task A_transient_failure_is_retried_on_the_same_session_without_rebuilding_it()
    {
        var factory = new FakeFactory((_, d) => Task.FromResult<IATMDevice>(new FakeDevice(d, n =>
            n == 2 ? Task.FromException<DeviceStatusSnapshot>(new XfsTransientException("busy", -1, "GetInfo")) : Task.FromResult<DeviceStatusSnapshot>(S.Card()))));
        var service = Build(factory);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Status is not null));
        await Task.Delay(300);
        Assert.Equal(1, factory.Creates);
        Assert.Equal(DeviceLinkState.Connected, Entry(service, "card").Link);
        Assert.Equal(0, Entry(service, "card").ConsecutiveFailures);
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Repeated_transient_failures_escalate_to_rebuilding_the_session()
    {
        var created = 0;
        var factory = new FakeFactory((n, d) =>
        {
            created = n;
            // first session always fails; second session is healthy
            return Task.FromResult<IATMDevice>(new FakeDevice(d, _ => n == 1
                ? Task.FromException<DeviceStatusSnapshot>(new XfsTransientException("busy", -1, "GetInfo"))
                : Task.FromResult<DeviceStatusSnapshot>(S.Card())));
        });
        var service = Build(factory);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Status is not null));
        Assert.Equal(2, created);
        Assert.Equal(DeviceLinkState.Connected, Entry(service, "card").Link);
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task A_fatal_error_rebuilds_the_session_immediately_and_disposes_the_old_device()
    {
        var devices = new List<FakeDevice>();
        var factory = new FakeFactory((n, d) =>
        {
            var dev = new FakeDevice(d, _ => n == 1
                ? Task.FromException<DeviceStatusSnapshot>(new XfsServiceHungException("GetInfo", 1, TimeSpan.FromSeconds(5)))
                : Task.FromResult<DeviceStatusSnapshot>(S.Card()));
            lock (devices) { devices.Add(dev); }
            return Task.FromResult<IATMDevice>(dev);
        });
        var service = Build(factory);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Status is not null));
        lock (devices)
        {
            Assert.Equal(2, devices.Count);
            Assert.True(devices[0].Disposed);
            Assert.Equal(1, devices[0].Reads); // never read again after the fatal error
        }

        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Repeated_connect_failures_become_unreachable_keep_probing_and_recover()
    {
        var healthy = false;
        var factory = new FakeFactory((_, d) => healthy
            ? Task.FromResult<IATMDevice>(new FakeDevice(d, _ => Task.FromResult<DeviceStatusSnapshot>(S.Card())))
            : Task.FromException<IATMDevice>(new XfsFatalException("no link", -1, "WFSOpen")));
        var service = Build(factory);
        var changes = new Collector<DeviceStateChange>();
        service.States.Changes.Subscribe(changes);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Link == DeviceLinkState.Unreachable));
        Assert.True(Entry(service, "card").Has(MonitoredCondition.Unreachable));
        var attemptsWhenUnreachable = factory.Creates;
        Assert.True(await Wait.UntilAsync(() => factory.Creates > attemptsWhenUnreachable)); // still probing

        healthy = true;
        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Link == DeviceLinkState.Connected));
        Assert.False(Entry(service, "card").Has(MonitoredCondition.Unreachable));
        Assert.Contains(changes.Items, c => c.Raised.Contains(MonitoredCondition.Unreachable));
        Assert.Contains(changes.Items, c => c.Cleared.Contains(MonitoredCondition.Unreachable));
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task A_configuration_error_marks_the_device_misconfigured_and_retries_only_slowly()
    {
        var factory = new FakeFactory((_, _) => Task.FromException<IATMDevice>(new XfsConfigurationException("service not found", -1, "WFSOpen")));
        var options = FastOptions.Create();
        options.MisconfiguredRetryInterval = TimeSpan.FromMilliseconds(200);
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Link == DeviceLinkState.Misconfigured));
        Assert.Contains("service not found", Entry(service, "card").LastError);
        await Task.Delay(150);
        Assert.InRange(factory.Creates, 1, 2); // not hammering
        await service.RemoveDeviceAsync("card");
    }

    [Fact] // CIM-006
    public async Task An_unsupported_category_keeps_the_session_and_does_not_rebuild_or_hammer()
    {
        var read = 0;
        var factory = new FakeFactory((_, d) =>
        {
            var dev = new FakeDevice(d, _ =>
            {
                Interlocked.Increment(ref read);
                return Task.FromException<DeviceStatusSnapshot>(new XfsProtocolException("WFSGetInfo failed: InvalidCategory (-19)", (int)XfsResultCode.InvalidCategory, "WFSGetInfo"));
            });
            return Task.FromResult<IATMDevice>(dev);
        });
        var options = FastOptions.Create();
        options.MisconfiguredRetryInterval = TimeSpan.FromMilliseconds(300);
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("cim", DeviceClass.CashAcceptor));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "cim").Link == DeviceLinkState.Misconfigured));
        await Task.Delay(250);

        Assert.Equal(1, factory.Creates);               // the session was never rebuilt
        Assert.InRange(Volatile.Read(ref read), 1, 2);  // and the same query was not repeated in a loop
        var reason = Entry(service, "cim").LastError!;
        Assert.Contains("InvalidCategory", reason);
        Assert.Contains("DeviceClass", reason);         // actionable
        await service.RemoveDeviceAsync("cim");
    }

    [Fact]
    public async Task A_critical_notification_triggers_an_early_read_well_before_the_next_poll()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        var factory = FakeFactory.Healthy(_ => S.Card());
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads == 1));
        await Task.Delay(50);

        factory.Devices[0].Raise(DeviceNotificationKind.HardwareError);

        Assert.True(await Wait.UntilAsync(() => factory.Devices[0].Reads >= 2, 2000));
        await service.RemoveDeviceAsync("card");
    }

    [Fact] // CIM-CASH-011 (reconciliation part): a user event (service events were already critical and already refresh) from a cash device schedules one bounded read-only status read, whatever its id means
    public async Task A_user_event_from_a_cash_device_schedules_an_early_status_read_but_one_from_a_card_reader_does_not()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        var factory = FakeFactory.Healthy(d => d.DeviceClass == DeviceClass.CardReader ? S.Card() : S.Cdm());
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("cash", DeviceClass.CashAcceptor));
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count == 2 && factory.Devices.All(d => d.Reads == 1)));
        await Task.Delay(50);

        var cash = factory.Devices.Single(d => d.Descriptor.DeviceId == "cash");
        var card = factory.Devices.Single(d => d.Descriptor.DeviceId == "card");
        card.Raise(DeviceNotificationKind.UserEvent);
        cash.Raise(DeviceNotificationKind.UserEvent);

        Assert.True(await Wait.UntilAsync(() => cash.Reads >= 2, 2000));
        Assert.Equal(1, card.Reads);
        await service.RemoveDeviceAsync("cash");
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task A_burst_of_notifications_is_served_by_one_read()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        options.RefreshDebounce = TimeSpan.FromMilliseconds(150);
        var factory = FakeFactory.Healthy(_ => S.Card());
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads == 1));
        await Task.Delay(50);

        for (var i = 0; i < 20; i++)
        {
            factory.Devices[0].Raise(DeviceNotificationKind.HardwareError);
        }

        Assert.True(await Wait.UntilAsync(() => factory.Devices[0].Reads >= 2, 2000));
        await Task.Delay(300);
        Assert.Equal(2, factory.Devices[0].Reads);
        await service.RemoveDeviceAsync("card");
    }

    private sealed class CaptureSink : IDeviceNotificationSink
    {
        public List<(DeviceDescriptor Device, DeviceNotification Notification)> Seen { get; } = [];

        public bool Throw { get; set; }

        public void OnNotification(DeviceDescriptor device, DeviceNotification notification)
        {
            lock (Seen)
            {
                Seen.Add((device, notification));
            }

            if (Throw)
            {
                throw new InvalidOperationException("sink failure");
            }
        }
    }

    [Fact]
    public async Task Every_notification_reaches_the_sinks_including_non_critical_ones_and_a_failing_sink_changes_nothing()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        var factory = FakeFactory.Healthy(_ => S.Card());
        var good = new CaptureSink();
        var bad = new CaptureSink { Throw = true };
        var cache = new DeviceStateCache(new DeviceHealthCalculator(), options.StaleAfterFor);
        var tracker = new AtmStateTracker(cache, new AtmStateAggregator(options));
        var service = new DeviceMonitoringService(factory, cache, tracker, new OptionsDeviceInventory(Options.Create(options)), Options.Create(options), sinks: [bad, good]);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads == 1));

        factory.Devices[0].Raise(DeviceNotificationKind.UserEvent);
        factory.Devices[0].Raise(DeviceNotificationKind.HardwareError);

        Assert.True(await Wait.UntilAsync(() => good.Seen.Count == 2, 2000));
        Assert.Equal([DeviceNotificationKind.UserEvent, DeviceNotificationKind.HardwareError], good.Seen.Select(x => x.Notification.Kind));
        Assert.All(good.Seen, x => Assert.Equal("card", x.Device.DeviceId));
        Assert.True(await Wait.UntilAsync(() => factory.Devices[0].Reads >= 2, 2000)); // the critical one still refreshed
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task User_events_do_not_trigger_reads()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        var factory = FakeFactory.Healthy(_ => S.Card());
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads == 1));

        factory.Devices[0].Raise(DeviceNotificationKind.UserEvent);
        await Task.Delay(200);

        Assert.Equal(1, factory.Devices[0].Reads);
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Application_disconnect_forces_a_new_session()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        var factory = FakeFactory.Healthy(_ => S.Card());
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads == 1));

        factory.Devices[0].Raise(DeviceNotificationKind.ApplicationDisconnected);

        Assert.True(await Wait.UntilAsync(() => factory.Creates == 2, 2000));
        Assert.True(factory.Devices[0].Disposed);
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Manual_refresh_request_reads_early()
    {
        var options = FastOptions.Create();
        options.DefaultPollInterval = TimeSpan.FromSeconds(30);
        var factory = FakeFactory.Healthy(_ => S.Card());
        var service = Build(factory, options);
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => factory.Devices.Count > 0 && factory.Devices[0].Reads == 1));
        await Task.Delay(50);

        Assert.True(service.RequestRefresh("card"));
        Assert.True(await Wait.UntilAsync(() => factory.Devices[0].Reads >= 2, 2000));
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Hosted_service_starts_the_inventory_and_stops_everything_on_shutdown()
    {
        var options = FastOptions.Create();
        options.Devices.Add(S.Desc("card", DeviceClass.CardReader));
        options.Devices.Add(S.Desc("siu", DeviceClass.Siu));
        options.Devices.Add(S.Desc("card", DeviceClass.CardReader)); // duplicate in the inventory must not kill start-up
        var factory = FakeFactory.Healthy(d => d.DeviceClass == DeviceClass.Siu ? S.Siu() : S.Card());
        var service = Build(factory, options);

        await service.StartAsync(CancellationToken.None);
        Assert.True(await Wait.UntilAsync(() => service.States.GetAll().Count(e => e.Status is not null) == 2));
        Assert.True(await Wait.UntilAsync(() => service.Atms.GetAll().Count == 1));

        await service.StopAsync(CancellationToken.None);

        Assert.All(factory.Devices, d => Assert.True(d.Disposed));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddDeviceAsync(S.Desc("late", DeviceClass.Siu)));
    }

    [Fact]
    public async Task One_failing_device_does_not_disturb_the_others()
    {
        var factory = new FakeFactory((_, d) => d.DeviceId == "bad"
            ? Task.FromException<IATMDevice>(new XfsFatalException("x", -1, "WFSOpen"))
            : Task.FromResult<IATMDevice>(new FakeDevice(d, _ => Task.FromResult<DeviceStatusSnapshot>(S.Card()))));
        var service = Build(factory);
        await service.AddDeviceAsync(S.Desc("bad", DeviceClass.CardReader, "B"));
        await service.AddDeviceAsync(S.Desc("good", DeviceClass.CardReader, "G"));

        Assert.True(await Wait.UntilAsync(() => Entry(service, "good").Link == DeviceLinkState.Connected));
        Assert.True(await Wait.UntilAsync(() => Entry(service, "bad").Link is DeviceLinkState.Recovering or DeviceLinkState.Unreachable));
        await service.RemoveDeviceAsync("bad");
        await service.RemoveDeviceAsync("good");
    }

    [Fact]
    public async Task Staleness_worker_flags_a_device_that_stops_answering_and_the_atm_follows()
    {
        var options = FastOptions.Create();
        options.StalenessSweepInterval = TimeSpan.FromMilliseconds(20);
        var answering = true;
        var factory = new FakeFactory((_, d) => Task.FromResult<IATMDevice>(new FakeDevice(d, async _ =>
        {
            if (!answering)
            {
                await Task.Delay(Timeout.Infinite);
            }

            return S.Card();
        })));
        var service = Build(factory, options);
        var worker = new StalenessWorker(
            (DeviceStateCache)service.States, (AtmStateTracker)service.Atms, Options.Create(options));
        await service.AddDeviceAsync(S.Desc("card", DeviceClass.CardReader));
        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").Status is not null));

        await worker.StartAsync(CancellationToken.None);
        answering = false;

        Assert.True(await Wait.UntilAsync(() => Entry(service, "card").IsStale, 5000));
        Assert.True(await Wait.UntilAsync(() => service.Atms.TryGet("ATM1", out var s) && s.IsStale));
        await worker.StopAsync(CancellationToken.None);
        await service.RemoveDeviceAsync("card");
    }

    [Fact]
    public async Task Registration_wires_the_engine_and_runs_as_hosted_services()
    {
        var factory = FakeFactory.Healthy(_ => S.Card());
        var services = new ServiceCollection()
            .AddSingleton<IDeviceFactory>(factory)
            .AddAtm360Monitoring(o =>
            {
                o.DefaultPollInterval = TimeSpan.FromMilliseconds(25);
                o.Devices.Add(S.Desc("card", DeviceClass.CardReader));
            });
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.Equal(2, hosted.Count);
        Assert.Same(provider.GetRequiredService<IDeviceMonitoringService>(), provider.GetRequiredService<DeviceMonitoringService>());
        Assert.Same(provider.GetRequiredService<IDeviceStateReader>(), provider.GetRequiredService<DeviceStateCache>());

        foreach (var h in hosted)
        {
            await h.StartAsync(CancellationToken.None);
        }

        var states = provider.GetRequiredService<IDeviceStateReader>();
        Assert.True(await Wait.UntilAsync(() => states.TryGet("card", out var e) && e.Status is not null));

        foreach (var h in hosted)
        {
            await h.StopAsync(CancellationToken.None);
        }
    }

    private sealed class Stop : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
