using Atm360.RemoteOperations;
using Atm360.ServiceManagement;

namespace Atm360.ServiceManagement.Tests;

internal sealed class FakeControl : IServiceControl
{
    public Dictionary<string, ServiceRunState> States { get; } = [];

    public List<string> Calls { get; } = [];

    public bool StartDies { get; set; }

    public bool RefuseStop { get; set; }

    public Dictionary<string, List<string>> Dependents { get; } = [];

    public Task<IReadOnlyList<string>> GetRunningDependentsAsync(string n, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Dependents.GetValueOrDefault(n) ?? []);

    public Task<ServiceRunState> GetStateAsync(string n, CancellationToken ct) => Task.FromResult(States.GetValueOrDefault(n, ServiceRunState.NotInstalled));

    public Task StopAsync(string n, CancellationToken ct)
    {
        Calls.Add("stop " + n);
        if (!RefuseStop)
        {
            States[n] = ServiceRunState.Stopped;
        }

        return Task.CompletedTask;
    }

    public Task StartAsync(string n, CancellationToken ct)
    {
        Calls.Add("start " + n);
        States[n] = StartDies ? ServiceRunState.Stopped : ServiceRunState.Running;
        return Task.CompletedTask;
    }

    public ServiceConfigInfo? ReadConfig(string n) => new(n, n, @"C:\Atm360\agent.exe", "LocalSystem", "Automatic", ["Dnscache"], null);
}

internal sealed class FakeSelf : ISelfRestarter
{
    public bool IsAvailable { get; set; } = true;

    public int Scheduled { get; private set; }

    public void ScheduleRestart(TimeSpan delay) => Scheduled++;
}

public class ServiceTests
{
    private static (ServiceManager Mgr, FakeControl Ctl, FakeSelf Self) Make(Action<ServiceManagementOptions>? tweak = null)
    {
        var o = new ServiceManagementOptions
        {
            ServiceMap = { ["Atm360Worker"] = "ATM360Worker", ["Atm360Agent"] = "ATM360Agent", ["XfsManager"] = "XFS_MANAGER" },
            StopTimeout = TimeSpan.FromMilliseconds(50),
            StartTimeout = TimeSpan.FromMilliseconds(50),
            StableFor = TimeSpan.FromMilliseconds(5),
            PollInterval = TimeSpan.FromMilliseconds(5),
        };
        tweak?.Invoke(o);
        var ctl = new FakeControl();
        ctl.States["ATM360Worker"] = ServiceRunState.Running;
        ctl.States["ATM360Agent"] = ServiceRunState.Running;
        var self = new FakeSelf();
        return (new ServiceManager(ctl, o, self, TimeProvider.System), ctl, self);
    }

    [Fact]
    public async Task Restart_stops_then_starts_and_verifies()
    {
        var (m, c, _) = Make();
        var r = await m.RestartAsync("Atm360Worker", default);
        Assert.True(r.Success, r.Summary);
        Assert.Equal(["stop ATM360Worker", "start ATM360Worker"], c.Calls);
    }

    [Fact]
    public async Task A_stopped_service_is_only_started()
    {
        var (m, c, _) = Make();
        c.States["ATM360Worker"] = ServiceRunState.Stopped;
        Assert.True((await m.RestartAsync("Atm360Worker", default)).Success);
        Assert.Equal(["start ATM360Worker"], c.Calls);
    }

    [Fact]
    public async Task A_service_that_will_not_stop_is_not_killed_or_started()
    {
        var (m, c, _) = Make();
        c.RefuseStop = true;
        var r = await m.RestartAsync("Atm360Worker", default);
        Assert.False(r.Success);
        Assert.Contains("did not stop", r.Summary);
        Assert.DoesNotContain("start ATM360Worker", c.Calls);
    }

    [Fact]
    public async Task A_service_that_starts_and_dies_is_not_reported_as_healed()
    {
        var (m, c, _) = Make();
        c.StartDies = true;
        var r = await m.RestartAsync("Atm360Worker", default);
        Assert.False(r.Success);
    }

    [Fact]
    public async Task An_unmapped_or_unmanaged_name_is_refused()
    {
        var (m, c, _) = Make();
        Assert.False((await m.RestartAsync("Atm360Projection", default)).Success);
        Assert.False((await m.RestartAsync("CashDispenserService", default)).Success);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task A_not_installed_service_fails_cleanly()
    {
        var (m, c, _) = Make();
        var r = await m.RestartAsync("XfsManager", default);
        Assert.False(r.Success);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task The_agent_restarts_itself_by_scheduling_an_exit_not_by_stopping_itself()
    {
        var (m, c, s) = Make();
        var r = await m.RestartAsync("Atm360Agent", default);
        Assert.True(r.Success);
        Assert.Equal(1, s.Scheduled);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task Self_restart_without_a_host_hook_fails()
    {
        var (m, _, s) = Make();
        s.IsAvailable = false;
        Assert.False((await m.RestartAsync("Atm360Agent", default)).Success);
        Assert.Equal(0, s.Scheduled);
    }

    [Fact]
    public async Task Two_restarts_of_one_service_do_not_run_together()
    {
        var (m, c, _) = Make(o => o.StableFor = TimeSpan.FromMilliseconds(200));
        var a = m.RestartAsync("Atm360Worker", default);
        var b = await m.RestartAsync("Atm360Worker", default);
        Assert.False(b.Success);
        Assert.Contains("already in progress", b.Summary);
        Assert.True((await a).Success);
    }

    [Fact]
    public async Task Handlers_work_through_the_manager()
    {
        var (m, _, _) = Make();
        var ctx = new HandlerContext(Guid.NewGuid(), Guid.NewGuid(), "T1", new Dictionary<string, string> { ["service"] = "Atm360Worker" });
        Assert.True((await new ServicesRestartHandler(m).HandleAsync(ctx, default)).Success);
        var list = await new ServicesListHandler(m).HandleAsync(ctx, default);
        Assert.Contains("Atm360Worker=Running", list.Summary);
        Assert.Contains("Atm360Projection=not mapped", list.Summary);
        var cfg = await new ServicesConfigCollectHandler(m).HandleAsync(ctx, default);
        Assert.Contains("exe=C:\\Atm360\\agent.exe", cfg.Summary);
    }

    [Fact]
    public void Handlers_are_accepted_by_the_registry_and_clear_of_the_guard()
    {
        var (m, _, _) = Make();
        var reg = new CommandHandlerRegistry(CommandCatalogue.Default, ServiceHandlers.Create(m));
        Assert.Equal(3, reg.Types.Count);
    }

    [Fact]
    public void Options_reject_unknown_logical_names_bad_names_and_prohibited_names()
    {
        var o = new ServiceManagementOptions { ServiceMap = { ["Spooler"] = "Spooler", ["Atm360Worker"] = "bad;name", ["XfsManager"] = "CashDispenserSvc" } };
        var e = o.Validate();
        Assert.Equal(3, e.Count);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\Atm360\\agent.exe\" --conn \"Server=x;Password=y\"", "C:\\Program Files\\Atm360\\agent.exe")]
    [InlineData("C:\\atm\\a.exe -k secret", "C:\\atm\\a.exe")]
    [InlineData(null, null)]
    public void Image_path_arguments_are_dropped(string? raw, string? expected) =>
        Assert.Equal(expected, ExeOnly(raw));

    private static string? ExeOnly(string? raw) => WindowsOnly.Exe(raw);
}

internal static class WindowsOnly
{
    public static string? Exe(string? raw) => typeof(WindowsServiceControl).GetMethod("ExecutableOnly", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [raw]) as string;
}

public class RestartGuardTests
{
    private sealed class ClockAt(DateTimeOffset utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utc;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static (ServiceManager Mgr, FakeControl Ctl) Make(string hhmm, Action<ServiceManagementOptions>? tweak = null)
    {
        var o = new ServiceManagementOptions
        {
            ServiceMap = { ["Atm360Worker"] = "ATM360Worker", ["Atm360Agent"] = "ATM360Agent" },
            StopTimeout = TimeSpan.FromMilliseconds(50),
            StartTimeout = TimeSpan.FromMilliseconds(50),
            StableFor = TimeSpan.FromMilliseconds(1),
            PollInterval = TimeSpan.FromMilliseconds(5),
        };
        tweak?.Invoke(o);
        var ctl = new FakeControl();
        ctl.States["ATM360Worker"] = ServiceRunState.Running;
        ctl.States["ATM360Agent"] = ServiceRunState.Running;
        var t = TimeSpan.Parse(hhmm, System.Globalization.CultureInfo.InvariantCulture);
        return (new ServiceManager(ctl, o, new FakeSelf(), new ClockAt(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) + t)), ctl);
    }

    [Theory]
    [InlineData("03:00", true)]
    [InlineData("01:59", false)]
    [InlineData("04:00", false)]
    public void A_daytime_window_includes_its_start_and_excludes_its_end(string now, bool inside) =>
        Assert.Equal(inside, new ServiceManagementOptions { MaintenanceWindows = ["02:00-04:00"] }.InMaintenanceWindow(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) + TimeSpan.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("23:30", true)]
    [InlineData("00:30", true)]
    [InlineData("12:00", false)]
    public void A_window_may_cross_midnight(string now, bool inside) =>
        Assert.Equal(inside, new ServiceManagementOptions { MaintenanceWindows = ["23:00-01:00"] }.InMaintenanceWindow(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) + TimeSpan.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void No_window_means_no_restriction_and_bad_windows_fail_validation()
    {
        Assert.True(new ServiceManagementOptions().InMaintenanceWindow(DateTimeOffset.UtcNow));
        foreach (var bad in new[] { "2-4", "02:00", "02:00-02:00", "25:00-26:00", "a-b" })
        {
            Assert.NotEmpty(new ServiceManagementOptions { MaintenanceWindows = [bad] }.Validate());
        }
    }

    [Fact]
    public async Task Outside_the_window_the_restart_is_refused_and_nothing_is_touched()
    {
        var (m, c) = Make("12:00", o => o.MaintenanceWindows = ["02:00-04:00"]);
        var r = await m.RestartAsync("Atm360Worker", default);
        Assert.False(r.Success);
        Assert.Contains("maintenance window", r.Summary);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task Inside_the_window_the_restart_runs()
    {
        var (m, c) = Make("03:00", o => o.MaintenanceWindows = ["02:00-04:00"]);
        Assert.True((await m.RestartAsync("Atm360Worker", default)).Success);
        Assert.Equal(2, c.Calls.Count);
    }

    [Fact]
    public async Task A_running_dependent_blocks_the_restart_and_is_named_and_nothing_is_stopped()
    {
        var (m, c) = Make("12:00");
        c.Dependents["ATM360Worker"] = ["ATM360Child"];
        var r = await m.RestartAsync("Atm360Worker", default);
        Assert.False(r.Success);
        Assert.Contains("ATM360Child", r.Summary);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task The_dependent_check_can_be_turned_off_by_site_policy()
    {
        var (m, c) = Make("12:00", o => o.RefuseWhenDependentsRunning = false);
        c.Dependents["ATM360Worker"] = ["ATM360Child"];
        Assert.True((await m.RestartAsync("Atm360Worker", default)).Success);
    }
}
