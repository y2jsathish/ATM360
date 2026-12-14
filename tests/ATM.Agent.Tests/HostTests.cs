using System.Text.Json;
using Atm360.Agent;
using Atm360.Devices.Vendors;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Atm360.Xfs.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ATM.Agent.Tests;

public class HostTests
{
    private static string[] Args(string dir, params string[] extra) =>
        [$"--Agent:DataDirectory={dir}", "--Agent:AgentId=ATM-TEST", "--Agent:HeartbeatInterval=00:00:01", "--Agent:HealthCheckInterval=00:00:01", .. extra];

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 5000)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    [Fact]
    public async Task The_whole_agent_starts_records_its_lifecycle_and_stops_cleanly()
    {
        using var dir = new TempDir();
        var args = Args(dir.Path);
        IReadOnlyList<AtmEvent> events;
        using (var host = AgentComposition.Build(args, s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false))
        {
            await host.StartAsync();
            var hb = Path.Combine(dir.Path, "heartbeat.json");
            Assert.True(await UntilAsync(() => File.Exists(hb)));
            Assert.Equal("Running", JsonDocument.Parse(File.ReadAllText(hb)).RootElement.GetProperty("State").GetString());
            var diag = JsonDocument.Parse(File.ReadAllText(hb)).RootElement.GetProperty("Diagnostics"); // the installer's level 2 verification reads this block
            Assert.True(diag.GetProperty("AgentRunning").GetBoolean());
            Assert.False(diag.GetProperty("XfsManagerConnected").GetBoolean()); // no XFS on this machine: nothing is claimed
            Assert.Equal(0, diag.GetProperty("ConnectedDevices").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(diag.GetProperty("HealthReason").GetString()));

            var journal = host.Services.GetRequiredService<IEventJournal>();
            Assert.IsType<FileEventJournal>(journal); // a directory under the data directory selects the durable journal
            // the heartbeat event is written after the heartbeat file and after the health event: wait for the event itself, not for a sequence number
            Assert.True(await UntilAsync(() => journal.Read(0, 1000).Events.Any(e => e.EventType == EventTypes.AgentHeartbeat)));

            var status = host.Services.GetRequiredService<IAgentStatusProvider>().GetStatus();
            Assert.Equal("ATM-TEST", status.AgentId);
            Assert.True(status.Events.ProcessorRunning);
            Assert.True(status.Events.DurableJournal);
            Assert.Equal(0, status.Devices.Total);
            Assert.True(status.Xfs is null || !status.Xfs.Started); // no usable XFS manager on this machine: reported (not started) rather than thrown

            await host.StopAsync();
            Assert.Equal("Stopped", JsonDocument.Parse(File.ReadAllText(hb)).RootElement.GetProperty("State").GetString());
            events = journal.Read(0, 1000).Events;
        }

        var types = events.Select(e => e.EventType).ToList();
        Assert.Contains(EventTypes.AgentStarted, types);
        Assert.Contains(EventTypes.AgentHeartbeat, types);
        Assert.Contains(EventTypes.AgentStopping, types);
        Assert.True(types.IndexOf(EventTypes.AgentStarted) < types.IndexOf(EventTypes.AgentStopping));
        Assert.All(events, e => Assert.Equal("ATM-TEST", e.AtmId));
        Assert.True(Directory.GetFiles(Path.Combine(dir.Path, "logs"), "agent-*.log").Length >= 1);
    }

    [Fact]
    public async Task A_crash_is_noticed_by_the_next_start()
    {
        using var dir = new TempDir();
        var args = Args(dir.Path);
        Directory.CreateDirectory(dir.Path);
        // simulate the previous process dying: a heartbeat left in the Running state
        File.WriteAllText(Path.Combine(dir.Path, "heartbeat.json"), "{\"State\":\"Running\",\"UpdatedUtc\":\"2026-01-01T00:00:00+00:00\"}");
        IReadOnlyList<AtmEvent> events;
        using (var host = AgentComposition.Build(args, s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false))
        {
            await host.StartAsync();
            var journal = host.Services.GetRequiredService<IEventJournal>();
            await host.StopAsync();
            events = journal.Read(0, 1000).Events;
        }

        var unclean = Assert.Single(events, e => e.EventType == EventTypes.UncleanShutdownDetected);
        Assert.Equal(SeverityLevel.Warning, unclean.Severity);
        Assert.Contains("2026-01-01", unclean.Attribute("previous_heartbeat_utc"));
    }

    [Fact]
    public async Task Hosted_services_start_in_dependency_order_and_stop_in_reverse()
    {
        using var dir = new TempDir();
        using var host = AgentComposition.Build(Args(dir.Path), s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false);
        var order = host.Services.GetServices<IHostedService>().Select(h => h.GetType().Name).ToList();
        Assert.Equal(
            ["AgentLifecycleService", "EventProcessor", "MonitoringEventSource", "DeviceMonitoringService", "StalenessWorker", "AgentHealthMonitor", "AgentHeartbeatService"],
            order.Where(n => n is not "WindowsServiceLifetime" and not "ConsoleLifetime" and not "HealthCheckPublisherHostedService").ToList());
        await Task.CompletedTask;
    }

    [Fact]
    public void Execute_cannot_be_enabled_from_configuration()
    {
        using var dir = new TempDir();
        using var host = AgentComposition.Build(Args(dir.Path, "--Xfs:EnableExecute=true", "--Xfs:AppId=SITE1", "--Xfs:DefaultCallTimeout=00:00:20"), s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false);
        var xfs = host.Services.GetRequiredService<XfsOptions>();
        Assert.False(xfs.EnableExecute);
        Assert.Equal("SITE1", xfs.AppId);
        Assert.Equal(TimeSpan.FromSeconds(20), xfs.DefaultCallTimeout);
    }

    [Fact]
    public void Shutdown_timeout_comes_from_configuration()
    {
        using var dir = new TempDir();
        using var host = AgentComposition.Build(Args(dir.Path, "--Agent:ShutdownTimeout=00:01:10"), s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false);
        Assert.Equal(TimeSpan.FromSeconds(70), host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value.ShutdownTimeout);
    }
}

public class ProgramTests
{
    private static async Task<(int Code, string Output)> Run(params string[] args)
    {
        var w = new StringWriter();
        var code = await AgentProgram.RunAsync(args, w);
        return (code, w.ToString());
    }

    [Fact]
    public async Task Version_and_help_succeed_and_an_unknown_argument_is_a_usage_error()
    {
        Assert.Equal(0, (await Run("--version")).Code);
        var help = await Run("--help");
        Assert.Equal(0, help.Code);
        Assert.Contains("--validate-config", help.Output);
        var bad = await Run("install");
        Assert.Equal(AgentExitCodes.Usage, bad.Code);
        Assert.Contains("Unknown argument", bad.Output);
    }

    [Fact]
    public async Task Validate_config_returns_zero_for_a_good_configuration_and_78_with_every_problem_for_a_bad_one()
    {
        using var dir = new TempDir();
        var good = await Run("--validate-config", $"--Agent:DataDirectory={dir.Path}");
        Assert.Equal(0, good.Code);
        Assert.Contains("valid", good.Output);

        var bad = await Run("--validate-config", $"--Agent:DataDirectory={dir.Path}", "--Monitoring:Devices:0:DeviceId=A", "--Monitoring:Devices:0:DeviceClass=Nope", "--EventProcessing:DedupWindow=00:00:00");
        Assert.Equal(AgentExitCodes.Configuration, bad.Code);
        Assert.Contains("LogicalName", bad.Output);
        Assert.Contains("DeviceClass 'Nope'", bad.Output);
        Assert.Contains("DedupWindow", bad.Output);
    }

    [Fact]
    public async Task Run_refuses_to_start_with_an_invalid_configuration()
    {
        using var dir = new TempDir();
        var r = await Run($"--Agent:DataDirectory={dir.Path}", "--Monitoring:Devices:0:DeviceId=A");
        Assert.Equal(AgentExitCodes.Configuration, r.Code);
        Assert.Contains("Invalid configuration", r.Output);
    }

    [Fact]
    public async Task Run_starts_and_returns_zero_when_asked_to_stop()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var w = new StringWriter();
        var task = AgentProgram.RunAsync(
            [$"--Agent:DataDirectory={dir.Path}", "--Agent:HeartbeatInterval=00:00:01"],
            w,
            s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()),
            cts.Token);
        var hb = Path.Combine(dir.Path, "heartbeat.json");
        var end = Environment.TickCount64 + 5000;
        while (!File.Exists(hb) && Environment.TickCount64 < end)
        {
            await Task.Delay(20);
        }

        Assert.True(File.Exists(hb));
        await cts.CancelAsync();
        Assert.Equal(0, await task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("Stopped", JsonDocument.Parse(File.ReadAllText(hb)).RootElement.GetProperty("State").GetString());
    }

    [Fact]
    public void Self_healing_is_off_by_default_and_adds_no_hosted_service()
    {
        using var dir = new TempDir();
        using var host = AgentComposition.Build([$"--Agent:DataDirectory={dir.Path}", "--Agent:AgentId=ATM-TEST"], s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false);
        Assert.DoesNotContain(host.Services.GetServices<IHostedService>(), h => h.GetType().Name is "SelfHealingService" or "CommandPollerService");
    }

    [Fact]
    public void Self_healing_refuses_to_start_without_agent_operations_and_refuses_level_three_policy()
    {
        using var dir = new TempDir();
        var ex = Assert.Throws<InvalidOperationException>(() => AgentComposition.Build(
            [$"--Agent:DataDirectory={dir.Path}", "--Agent:AgentId=ATM-TEST", "--RemoteOperations:Agent:SelfHealing:Enabled=true", "--RemoteOperations:Agent:SelfHealing:AllowedAutoActions:0=middleware.restart:x"],
            s => s.AddSingleton<IDeviceFactory>(new FakeDeviceFactory()), useEventLog: false));
        Assert.Contains("needs RemoteOperations:Agent:Enabled", ex.Message);
        Assert.Contains("Level 3", ex.Message);
    }
}
