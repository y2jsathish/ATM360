using System.Text.Json;
using Atm360.Agent;
using Atm360.Devices.Vendors;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Atm360.Xfs;
using Atm360.Xfs.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ATM.Agent.Tests;

public class HealthCheckTests
{
    private static readonly HealthCheckContext Ctx = new();

    private sealed class Engine : IDisposable
    {
        public ServiceProvider Sp { get; }

        public ManualTime Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        public Engine(Action<EventProcessingOptions>? configure = null)
        {
            var s = new ServiceCollection();
            s.AddSingleton<TimeProvider>(Time);
            s.AddAtm360EventProcessing(o => { o.IdleTick = TimeSpan.FromHours(1); configure?.Invoke(o); });
            s.AddSingleton<IDeviceStateReader>(new FakeDevices());
            s.AddSingleton<IAtmStateReader>(new AtmStateTracker(new DeviceStateCache(new DeviceHealthCalculator(), _ => TimeSpan.FromMinutes(1)), new AtmStateAggregator(new MonitoringOptions())));
            Sp = s.BuildServiceProvider();
            _runtime = new AgentRuntimeInfo(Time);
        }

        public EventProcessor Processor => Sp.GetRequiredService<EventProcessor>();

        private readonly AgentRuntimeInfo _runtime;

        public EventEngineHealthCheck Check(AgentOptions? a = null) => new(
            Processor, Sp.GetRequiredService<EventProcessingMetrics>(), Sp.GetRequiredService<EventQueue>(), Sp.GetRequiredService<EventProcessingOptions>(), a ?? new AgentOptions(), _runtime, Time);

        public async Task StartAndWaitAsync()
        {
            await Processor.StartAsync(CancellationToken.None);
            for (var i = 0; i < 200 && !Processor.IsRunning; i++)
            {
                await Task.Delay(10);
            }

            Assert.True(Processor.IsRunning);
        }

        public void Dispose() => Sp.Dispose();
    }

    [Fact]
    public async Task Event_engine_is_unhealthy_before_the_processor_runs_healthy_while_it_runs_and_unhealthy_when_it_goes_quiet()
    {
        using var e = new Engine();
        var check = e.Check();
        Assert.Equal(HealthStatus.Degraded, (await check.CheckHealthAsync(Ctx)).Status); // inside the start-up grace
        e.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(Ctx)).Status);

        await e.StartAndWaitAsync();
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(Ctx)).Status);

        e.Time.Advance(TimeSpan.FromMinutes(5)); // the loop sleeps for an hour in this test, so it cannot refresh its activity time
        var stalled = await check.CheckHealthAsync(Ctx);
        Assert.Equal(HealthStatus.Unhealthy, stalled.Status);
        Assert.Contains("silent", stalled.Description);
        await e.Processor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Drops_journal_failures_and_poison_events_degrade_once_and_then_clear()
    {
        using var e = new Engine();
        await e.StartAndWaitAsync();
        var check = e.Check();
        var metrics = e.Sp.GetRequiredService<EventProcessingMetrics>();
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(Ctx)).Status);

        metrics.Dropped(3, 1);
        metrics.JournalFailed();
        metrics.Poison();
        var degraded = await check.CheckHealthAsync(Ctx);
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Contains("dropped", degraded.Description);
        Assert.Contains("journal", degraded.Description);
        Assert.Contains("crashed", degraded.Description);

        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(Ctx)).Status); // nothing new since the last check
        await e.Processor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_filling_queue_is_degraded()
    {
        using var e = new Engine(o => { o.NormalQueueCapacity = 5; o.CriticalQueueCapacity = 5; });
        await e.StartAndWaitAsync();
        // a separate queue that nothing drains, so the depth is exact
        var options = e.Sp.GetRequiredService<EventProcessingOptions>();
        var queue = new EventQueue(options);
        var factory = e.Sp.GetRequiredService<AtmEventFactory>();
        for (var i = 0; i < 9; i++)
        {
            queue.Submit(factory.Create("A", EventClass.System, "t", i < 5 ? SeverityLevel.Warning : SeverityLevel.Major, e.Time.GetUtcNow(), "d" + i));
        }

        var check = new EventEngineHealthCheck(e.Processor, e.Sp.GetRequiredService<EventProcessingMetrics>(), queue, options, new AgentOptions(), new AgentRuntimeInfo(e.Time), e.Time);
        var r = await check.CheckHealthAsync(Ctx);
        await e.Processor.StopAsync(CancellationToken.None);
        Assert.Equal(HealthStatus.Degraded, r.Status);
        Assert.Contains("queue is 9 of 10", r.Description);
    }

    [Fact]
    public async Task Devices_check_with_nothing_configured_is_degraded()
    {
        Assert.Equal(HealthStatus.Degraded, (await new DevicesHealthCheck(new FakeDevices()).CheckHealthAsync(Ctx)).Status);
    }

    [Fact]
    public async Task Devices_check_grades_by_how_many_can_be_read()
    {
        var ok = FakeDevices.Entry("a", DeviceLinkState.Connected);
        var gone = FakeDevices.Entry("b", DeviceLinkState.Unreachable);
        var bad = FakeDevices.Entry("c", DeviceLinkState.Misconfigured);
        Assert.Equal(HealthStatus.Healthy, (await new DevicesHealthCheck(new FakeDevices(ok)).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Degraded, (await new DevicesHealthCheck(new FakeDevices(ok, gone)).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Degraded, (await new DevicesHealthCheck(new FakeDevices(FakeDevices.Entry("a", DeviceLinkState.Connected, stale: true))).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Unhealthy, (await new DevicesHealthCheck(new FakeDevices(gone, bad)).CheckHealthAsync(Ctx)).Status);
    }

    private static XfsHealthCheck Xfs(XfsManagerStatistics? stats, Exception? throws, params Atm360.Monitoring.DeviceStateEntry[] devices)
    {
        var s = new ServiceCollection();
        s.AddSingleton<IXfsManager>(new FakeXfs(stats, throws));
        return new XfsHealthCheck(s.BuildServiceProvider(), new FakeDevices(devices));
    }

    private static XfsManagerStatistics Stats(bool started, long trips = 0) => new(started, null, started ? 1 : 0, 10, 0, trips, default!);

    [Fact]
    public async Task Xfs_check_covers_unavailable_not_started_started_and_hung_calls()
    {
        var device = FakeDevices.Entry("a", DeviceLinkState.Connecting);
        Assert.Equal(HealthStatus.Unhealthy, (await Xfs(null, new PlatformNotSupportedException("no msxfs"), device).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Healthy, (await Xfs(Stats(false), null).CheckHealthAsync(Ctx)).Status); // nothing configured, nothing to start
        Assert.Equal(HealthStatus.Degraded, (await Xfs(Stats(false), null, device).CheckHealthAsync(Ctx)).Status);
        var running = Xfs(Stats(true), null, device);
        Assert.Equal(HealthStatus.Healthy, (await running.CheckHealthAsync(Ctx)).Status);
        var hung = Xfs(Stats(true, trips: 2), null, device);
        Assert.Equal(HealthStatus.Degraded, (await hung.CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Healthy, (await hung.CheckHealthAsync(Ctx)).Status); // trips counted since the last check
    }

    private sealed class Disk(long? free) : IFreeSpaceProvider
    {
        public long? FreeBytes(string path) => free;
    }

    [Fact]
    public async Task Journal_storage_check_grades_free_space_and_flags_a_volatile_journal()
    {
        var a = new AgentOptions { DiskLowBytes = 1000, DiskCriticalBytes = 100 };
        var events = new EventProcessingOptions { JournalDirectory = "/x" };
        using var file = new InMemoryEventJournal();
        Assert.Equal(HealthStatus.Degraded, (await new JournalStorageHealthCheck(file, events, a, new Disk(5000)).CheckHealthAsync(Ctx)).Status);

        using var dir = new TempDir();
        var opts = new EventProcessingOptions { JournalDirectory = dir.Path };
        using var durable = new FileEventJournal(opts);
        Assert.Equal(HealthStatus.Healthy, (await new JournalStorageHealthCheck(durable, opts, a, new Disk(5000)).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Degraded, (await new JournalStorageHealthCheck(durable, opts, a, new Disk(500)).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Unhealthy, (await new JournalStorageHealthCheck(durable, opts, a, new Disk(50)).CheckHealthAsync(Ctx)).Status);
        Assert.Equal(HealthStatus.Degraded, (await new JournalStorageHealthCheck(durable, opts, a, new Disk(null)).CheckHealthAsync(Ctx)).Status);
    }

    [Fact]
    public async Task Health_monitor_keeps_the_latest_report_and_raises_an_event_only_when_the_status_changes()
    {
        var current = HealthStatus.Healthy;
        var s = new ServiceCollection();
        s.AddHealthChecks().AddCheck("probe", () => new HealthCheckResult(current, "probe says " + current));
        s.AddLogging();
        using var sp = s.BuildServiceProvider();
        var options = new EventProcessingOptions();
        var queue = new EventQueue(options);
        var monitor = new AgentHealthMonitor(sp.GetRequiredService<HealthCheckService>(), new AgentOptions { AgentId = "ATM9" }, new AtmEventFactory(new EventAttributeSanitizer(options)), queue, TimeProvider.System);

        Assert.Null(monitor.Last);
        await monitor.RunOnceAsync(default);
        await monitor.RunOnceAsync(default);
        Assert.True(queue.TryDequeue(out var first)); // None -> Healthy is reported once
        Assert.False(queue.TryDequeue(out _));
        Assert.Equal(SeverityLevel.Info, first.Severity);

        current = HealthStatus.Unhealthy;
        await monitor.RunOnceAsync(default);
        Assert.True(queue.TryDequeue(out var bad));
        Assert.Equal(EventTypes.AgentHealthChanged, bad.EventType);
        Assert.Equal(SeverityLevel.Major, bad.Severity);
        Assert.Equal("ATM9", bad.AtmId);
        Assert.Equal("Healthy", bad.Attribute("previous"));
        Assert.Contains("probe says Unhealthy", bad.Attribute("detail"));
        Assert.Equal(HealthStatus.Unhealthy, monitor.Overall);

        current = HealthStatus.Healthy;
        await monitor.RunOnceAsync(default);
        Assert.True(queue.TryDequeue(out var recovered));
        Assert.Equal(SeverityLevel.Info, recovered.Severity);
    }
}

public class HeartbeatAndLifecycleTests
{
    private static (AgentOptions Agent, HeartbeatFile File, AtmEventFactory Factory, EventQueue Queue, ManualTime Time, FakeStatus Status) Parts(string dir, Action<AgentOptions>? c = null)
    {
        var a = new AgentOptions { AgentId = "ATM1", DataDirectory = dir };
        c?.Invoke(a);
        var o = new EventProcessingOptions();
        return (a, new HeartbeatFile(a), new AtmEventFactory(new EventAttributeSanitizer(o)), new EventQueue(o), new ManualTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)), new FakeStatus());
    }

    private sealed class FakeStatus : IAgentStatusProvider
    {
        public AgentStatus GetStatus(string state = "Running") => new()
        {
            AgentId = "ATM1",
            Version = "1.2.3",
            ProcessId = 7,
            State = state,
            StartedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            UpdatedUtc = new DateTimeOffset(2026, 1, 1, 0, 1, 0, TimeSpan.Zero),
            Health = "Healthy",
            Devices = new DeviceSummary(1, 0, 1, 0, 0, 0, 0),
            Events = new EventEngineSummary(true, DateTimeOffset.UtcNow, 0, 5, 5, 5, 0, 0, 0, true),
        };
    }

    [Fact]
    public void Heartbeat_file_round_trips_atomically_and_a_corrupt_file_reads_as_nothing()
    {
        using var d = new TempDir();
        var (_, file, _, _, _, status) = Parts(d.Path);
        Assert.Null(file.ReadPrevious());
        file.Write(status.GetStatus("Running"));
        Assert.False(File.Exists(file.Path + ".tmp"));
        var prev = file.ReadPrevious();
        Assert.Equal("Running", prev!.Value.State);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 1, 0, TimeSpan.Zero), prev.Value.UpdatedUtc);
        using var doc = JsonDocument.Parse(File.ReadAllText(file.Path));
        Assert.Equal("ATM1", doc.RootElement.GetProperty("AgentId").GetString());
        Assert.Equal(60, doc.RootElement.GetProperty("UptimeSeconds").GetDouble());

        File.WriteAllText(file.Path, "{ not json");
        Assert.Null(file.ReadPrevious());
    }

    [Fact]
    public void Beat_refreshes_the_file_every_time_and_the_event_only_once_per_event_interval()
    {
        using var d = new TempDir();
        var (a, file, factory, queue, time, status) = Parts(d.Path, o => o.HeartbeatEventInterval = TimeSpan.FromMinutes(5));
        var svc = new AgentHeartbeatService(a, file, status, factory, queue, time);
        svc.Beat();
        svc.Beat();
        Assert.True(File.Exists(file.Path));
        Assert.True(queue.TryDequeue(out var hb));
        Assert.Equal(EventTypes.AgentHeartbeat, hb.EventType);
        Assert.Equal("Healthy", hb.Attribute("status"));
        Assert.Equal("ATM1", hb.AtmId);
        Assert.False(queue.TryDequeue(out _));
        time.Advance(TimeSpan.FromMinutes(6));
        svc.Beat();
        Assert.True(queue.TryDequeue(out _));
    }

    [Fact]
    public async Task A_previous_run_left_in_the_running_state_is_reported_as_an_unclean_shutdown_and_a_clean_stop_is_not()
    {
        using var d = new TempDir();
        var (a, file, factory, queue, time, status) = Parts(d.Path);
        var life = new FakeLifetime();
        var runtime = new AgentRuntimeInfo(time);

        file.Write(status.GetStatus("Running")); // what a crash leaves behind
        var first = new AgentLifecycleService(a, file, status, runtime, factory, queue, life, time);
        await first.StartAsync(default);
        var types = Drain(queue);
        Assert.Contains(EventTypes.UncleanShutdownDetected, types);
        Assert.Contains(EventTypes.AgentStarted, types);
        Assert.Equal("Running", file.ReadPrevious()!.Value.State);

        life.StopApplication();
        Assert.Contains(EventTypes.AgentStopping, Drain(queue));
        await first.StopAsync(default);
        Assert.Equal("Stopped", file.ReadPrevious()!.Value.State);

        var second = new AgentLifecycleService(a, file, status, runtime, factory, queue, new FakeLifetime(), time);
        await second.StartAsync(default);
        var again = Drain(queue);
        Assert.DoesNotContain(EventTypes.UncleanShutdownDetected, again);
        Assert.Contains(EventTypes.AgentStarted, again);
    }

    [Fact]
    public async Task An_unwritable_heartbeat_location_does_not_stop_the_agent()
    {
        using var d = new TempDir();
        var blocker = Path.Combine(d.Path, "blocker");
        File.WriteAllText(blocker, "x");
        var (a, file, factory, queue, time, status) = Parts(Path.Combine(blocker, "sub")); // a path under a file cannot be created
        var life = new AgentLifecycleService(a, file, status, new AgentRuntimeInfo(time), factory, queue, new FakeLifetime(), time);
        await life.StartAsync(default);
        await life.StopAsync(default);
        Assert.Contains(EventTypes.AgentStarted, Drain(queue));
        new AgentHeartbeatService(a, file, status, factory, queue, time).Beat();
    }

    private static List<string> Drain(EventQueue q)
    {
        var l = new List<string>();
        while (q.TryDequeue(out var e))
        {
            l.Add(e.EventType);
        }

        return l;
    }
}

public class FatalHandlerTests
{
    private sealed class Recorder : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void An_unhandled_exception_is_logged_as_critical_and_says_the_process_will_be_restarted()
    {
        var r = new Recorder();
        FatalErrorHandler.Report(r, new InvalidOperationException("boom"), terminating: true);
        var e = Assert.Single(r.Entries);
        Assert.Equal(LogLevel.Critical, e.Level);
        Assert.Contains("restarted", e.Message);
    }
}
