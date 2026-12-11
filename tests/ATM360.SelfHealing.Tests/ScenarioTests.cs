using Atm360.RemoteOperations;
using Atm360.SelfHealing;
using Atm360.ServiceManagement;

namespace Atm360.SelfHealing.Tests;

internal sealed class Signals : IHealingSignals
{
    public double? Mem { get; set; }

    public double? Cpu { get; set; }

    public double? Disk { get; set; }

    public bool? Server { get; set; }

    public bool? Net { get; set; }

    public double? OwnMemoryMegabytes() => Mem;

    public double? CpuPercent() => Cpu;

    public double? SystemDriveFreePercent() => Disk;

    public bool? ServerReachable() => Server;

    public bool? NetworkAdapterUp() => Net;
}

internal sealed class Ctl : IServiceControl
{
    public ServiceRunState State { get; set; } = ServiceRunState.Stopped;

    public int Starts { get; private set; }

    public Task<ServiceRunState> GetStateAsync(string n, CancellationToken ct) => Task.FromResult(State);

    public Task StopAsync(string n, CancellationToken ct) => Task.CompletedTask;

    public Task StartAsync(string n, CancellationToken ct)
    {
        Starts++;
        State = ServiceRunState.Running;
        return Task.CompletedTask;
    }

    public ServiceConfigInfo? ReadConfig(string n) => null;
}

public class ScenarioTests
{
    private static (IReadOnlyList<HealingScenario> S, SelfHealingOptions O, Signals Sig, Ctl C, ServiceManager M, CommandHandlerRegistry Reg) Make(Action<SelfHealingOptions>? tweak = null)
    {
        var so = new ServiceManagementOptions { ServiceMap = { ["Atm360Worker"] = "W", ["XfsManager"] = "X", ["Atm360Agent"] = "A" }, StableFor = TimeSpan.FromMilliseconds(1), PollInterval = TimeSpan.FromMilliseconds(1), StopTimeout = TimeSpan.FromMilliseconds(50), StartTimeout = TimeSpan.FromMilliseconds(50) };
        var c = new Ctl();
        var m = new ServiceManager(c, so, new UnavailableSelfRestarter(), TimeProvider.System);
        var reg = new CommandHandlerRegistry(CommandCatalogue.Default, ServiceHandlers.Create(m));
        var o = new SelfHealingOptions { Enabled = true, WatchedServices = ["Atm360Worker", "XfsManager"], AllowedAutoActions = ["services.restart:Atm360Worker"], Debounce = TimeSpan.Zero };
        tweak?.Invoke(o);
        var sig = new Signals();
        return (BuiltInScenarios.Create(o, CommandCatalogue.Default, reg, m, sig, TimeProvider.System), o, sig, c, m, reg);
    }

    [Fact]
    public async Task A_stopped_watched_service_is_restarted_when_site_policy_allows_it()
    {
        var (s, o, _, c, _, _) = Make();
        var e = new SelfHealingEngine(o, s.Where(x => x.Name == "ServiceStopped.Atm360Worker").ToList(), new UnknownIdleGate(), new Sink(), new Clock());
        await e.TickAsync(default);
        await e.TickAsync(default);
        Assert.Equal(1, c.Starts);
    }

    [Fact]
    public async Task The_xfs_manager_restart_is_customer_impacting_and_never_runs_on_an_unknown_gate_even_if_allowed()
    {
        var (s, o, _, c, _, _) = Make(o => o.AllowedAutoActions.Add("services.restart:XfsManager"));
        var sink = new Sink();
        var e = new SelfHealingEngine(o, s.Where(x => x.Name == "ServiceStopped.XfsManager").ToList(), new UnknownIdleGate(), sink, new Clock());
        await e.TickAsync(default);
        await e.TickAsync(default);
        Assert.Equal(0, c.Starts);
        Assert.Contains(HealingEventKind.Escalated, sink.Kinds);
    }

    [Fact]
    public async Task Signals_that_cannot_be_read_never_count_as_a_problem()
    {
        var (s, _, sig, _, _, _) = Make();
        foreach (var sc in s.Where(x => !x.Name.StartsWith("ServiceStopped", StringComparison.Ordinal)))
        {
            Assert.False((await sc.Detect(default)).Active, sc.Name);
        }

        sig.Mem = 9999;
        sig.Cpu = 99;
        sig.Disk = 2;
        sig.Server = false;
        sig.Net = false;
        foreach (var sc in s.Where(x => !x.Name.StartsWith("ServiceStopped", StringComparison.Ordinal)))
        {
            Assert.True((await sc.Detect(default)).Active, sc.Name);
        }
    }

    [Fact]
    public void Only_memory_disk_and_service_scenarios_have_actions()
    {
        var (s, _, _, _, _, _) = Make(o => o.CleanupDirectories.Add(Path.GetTempPath()));
        var withActions = s.Where(x => x.Actions.Count > 0).Select(x => x.Name).Order().ToArray();
        Assert.Equal(["DiskLow", "MemoryHigh", "ServiceStopped.Atm360Worker", "ServiceStopped.XfsManager"], withActions);
        Assert.DoesNotContain(s.SelectMany(x => x.Actions), a => a.Level > RiskLevel.Level2);
    }

    [Fact]
    public void Command_actions_refuse_level_three_unknown_and_prohibited_commands()
    {
        var (_, _, _, _, _, reg) = Make();
        Assert.Throws<ArgumentException>(() => new CommandAction(CommandCatalogue.Default, reg, "middleware.restart", "x", "y", true));
        Assert.Throws<ArgumentException>(() => new CommandAction(CommandCatalogue.Default, reg, "atmapp.restart", "x", "y", true));
        Assert.Throws<ArgumentException>(() => new CommandAction(CommandCatalogue.Default, reg, "cash.dispense", "x", "y", true));
        Assert.Throws<ArgumentException>(() => new CommandAction(CommandCatalogue.Default, reg, "services.restart", "service", "CashDispenser", false));
    }

    [Fact]
    public void Options_reject_level_three_prohibited_and_unknown_policy()
    {
        var bad = new SelfHealingOptions { Enabled = true, AllowedAutoActions = ["middleware.restart:x", "dispense.cash:x", "nope:x"], WatchedServices = ["Spooler"] };
        var e = bad.Validate(CommandCatalogue.Default);
        Assert.True(e.Count >= 4, string.Join("|", e));
        Assert.Empty(new SelfHealingOptions { Enabled = true, AllowedAutoActions = ["services.restart:Atm360Worker", "cleanup:own-files"] }.Validate(CommandCatalogue.Default));
        Assert.Empty(new SelfHealingOptions { Enabled = false, AllowedAutoActions = ["middleware.restart:x"] }.Validate(CommandCatalogue.Default));
    }

    [Fact]
    public async Task Cleanup_removes_only_old_collectable_files_in_the_configured_directory()
    {
        var dir = Directory.CreateTempSubdirectory("atm360-clean").FullName;
        try
        {
            var old = DateTime.UtcNow.AddDays(-30);
            string[] names = ["agent.log", "bundle.zip", "journal.log", "card-events.log", "keep-new.log", "notes.txt", "key.pem"];
            foreach (var n in names)
            {
                var p = Path.Combine(dir, n);
                File.WriteAllText(p, "x");
                if (n != "keep-new.log")
                {
                    File.SetLastWriteTimeUtc(p, old);
                }
            }

            var sub = Directory.CreateDirectory(Path.Combine(dir, "sub")).FullName;
            File.WriteAllText(Path.Combine(sub, "nested.log"), "x");
            File.SetLastWriteTimeUtc(Path.Combine(sub, "nested.log"), old);

            var r = await new CleanupAction([dir], TimeSpan.FromDays(14), TimeProvider.System).RunAsync(default);
            Assert.True(r.Success);
            var left = Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).Order().ToArray();
            Assert.Equal(["card-events.log", "journal.log", "keep-new.log", "key.pem", "notes.txt"], left);
            Assert.True(File.Exists(Path.Combine(sub, "nested.log")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
