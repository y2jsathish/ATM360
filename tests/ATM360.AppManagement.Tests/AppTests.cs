using Atm360.AppManagement;
using Atm360.RemoteOperations;
using Atm360.ServiceManagement;

namespace Atm360.AppManagement.Tests;

internal sealed class FakeProbe : IAppProbe
{
    public int Processes { get; set; } = 1;

    public string? Version { get; set; } = "5.2.1.0";

    public int? Health { get; set; } = 200;

    public int ProcessCount(string processName) => Processes;

    public string? FileVersion(string path) => Version;

    public Task<int?> HealthAsync(string url, CancellationToken ct) => Task.FromResult(Health);
}

internal sealed class Ctl : IServiceControl
{
    public ServiceRunState State { get; set; } = ServiceRunState.Running;

    public int Starts { get; private set; }

    public Task<ServiceRunState> GetStateAsync(string n, CancellationToken ct) => Task.FromResult(State);

    public Task StopAsync(string n, CancellationToken ct)
    {
        State = ServiceRunState.Stopped;
        return Task.CompletedTask;
    }

    public Task StartAsync(string n, CancellationToken ct)
    {
        Starts++;
        State = ServiceRunState.Running;
        return Task.CompletedTask;
    }

    public ServiceConfigInfo? ReadConfig(string n) => null;
}

public class AppTests
{
    private static (AppManager M, FakeProbe P, Ctl C) Make(AppEntry? entry = null)
    {
        var so = new ServiceManagementOptions
        {
            ServiceMap = { ["MonitoringAgent"] = "Mon" },
            StableFor = TimeSpan.FromMilliseconds(1),
            PollInterval = TimeSpan.FromMilliseconds(1),
            StopTimeout = TimeSpan.FromMilliseconds(50),
            StartTimeout = TimeSpan.FromMilliseconds(50),
        };
        var ctl = new Ctl();
        var sm = new ServiceManager(ctl, so, new UnavailableSelfRestarter(), TimeProvider.System);
        var ao = new AppManagementOptions
        {
            Applications =
            {
                ["MonitoringService"] = entry ?? new AppEntry { Service = "MonitoringAgent", ProcessName = "mon", ExecutablePath = "x", HealthUrl = "http://127.0.0.1:9/h", MinVersion = "5.0", MaxVersion = "5.9" },
            },
        };
        var p = new FakeProbe();
        return (new AppManager(ao, p, sm), p, ctl);
    }

    [Fact]
    public async Task Healthy_application_reports_version_and_verdict()
    {
        var (m, _, _) = Make();
        var s = await m.StatusAsync("MonitoringService", default);
        Assert.True(s!.Healthy);
        Assert.Equal(VersionVerdict.Compatible, s.Verdict);
    }

    [Fact]
    public async Task Failed_health_probe_or_missing_process_is_unhealthy()
    {
        var (m, p, _) = Make();
        p.Health = 500;
        Assert.False((await m.StatusAsync("MonitoringService", default))!.Healthy);
        p.Health = 200;
        p.Processes = 0;
        Assert.False((await m.StatusAsync("MonitoringService", default))!.Healthy);
        p.Processes = 1;
        p.Health = null;
        Assert.False((await m.StatusAsync("MonitoringService", default))!.Healthy);
    }

    [Theory]
    [InlineData("4.9.0.0", VersionVerdict.TooOld)]
    [InlineData("6.0.0.0 (build 7)", VersionVerdict.TooNew)]
    [InlineData("5.5.0.1", VersionVerdict.Compatible)]
    [InlineData("garbage", VersionVerdict.Unknown)]
    [InlineData(null, VersionVerdict.Unknown)]
    public void Version_verdicts(string? v, VersionVerdict expected) => Assert.Equal(expected, Compatibility.Check(v, "5.0", "5.9"));

    [Fact]
    public async Task Restart_goes_through_the_service_manager()
    {
        var (m, _, c) = Make();
        var r = await m.RestartAsync("MonitoringService", default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(1, c.Starts);
    }

    [Fact]
    public async Task An_application_without_a_service_cannot_be_restarted()
    {
        var (m, _, c) = Make(new AppEntry { ProcessName = "mon" });
        var r = await m.RestartAsync("MonitoringService", default);
        Assert.False(r.Success);
        Assert.Equal(0, c.Starts);
        Assert.False((await m.RestartAsync("Atm360Component", default)).Success);
    }

    [Fact]
    public void Health_urls_must_be_loopback()
    {
        var bad = new AppManagementOptions { Applications = { ["MonitoringService"] = new AppEntry { HealthUrl = "http://10.1.2.3/health" } } };
        Assert.Single(bad.Validate());
        var ok = new AppManagementOptions { Applications = { ["MonitoringService"] = new AppEntry { HealthUrl = "http://localhost:8080/health", MinVersion = "1.0" } } };
        Assert.Empty(ok.Validate());
        var unknown = new AppManagementOptions { Applications = { ["Notepad"] = new AppEntry() } };
        Assert.Single(unknown.Validate());
    }

    [Fact]
    public void Handlers_are_accepted_by_the_registry()
    {
        var (m, _, _) = Make();
        Assert.Equal(2, new CommandHandlerRegistry(CommandCatalogue.Default, AppHandlers.Create(m)).Types.Count);
    }

    [Fact]
    public void Compatibility_matrix_finds_old_new_and_missing_dependencies()
    {
        CompatibilityRule[] rules =
        [
            new("agent", "2.0", "2.9", "worker", "2.1"),
            new("vynamic", "1.0", "1.4"),
        ];
        Assert.Empty(CompatibilityEvaluator.Evaluate(rules, new Dictionary<string, string> { ["agent"] = "2.3", ["worker"] = "2.1.5", ["vynamic"] = "1.2" }));
        var f = CompatibilityEvaluator.Evaluate(rules, new Dictionary<string, string> { ["agent"] = "2.3", ["worker"] = "2.0", ["vynamic"] = "1.9" });
        Assert.Equal(2, f.Count);
        var g = CompatibilityEvaluator.Evaluate(rules, new Dictionary<string, string> { ["agent"] = "1.0" });
        Assert.Equal(2, g.Count);   // too old, and its worker is missing
    }
}

public class VynamicViewTests
{
    private sealed class Rec : IVynamicViewReporter
    {
        public List<string> Log { get; } = [];

        public void Raised(string condition, string detail) => Log.Add("raise " + condition);

        public void Cleared(string condition, string detail) => Log.Add("clear " + condition);
    }

    private static AppStatus S(bool healthy, VersionVerdict v = VersionVerdict.Compatible) => new("VynamicViewComponent", ServiceRunState.Running, 1, "5.2", v, 200, healthy);

    [Fact]
    public void A_single_bad_sample_does_not_raise_two_in_a_row_do_and_one_good_sample_clears()
    {
        var rec = new Rec();
        var t = new VynamicViewTracker(2, rec);
        t.Observe(VynamicViewEvaluator.Evaluate(S(false)));
        Assert.Empty(rec.Log);
        t.Observe(VynamicViewEvaluator.Evaluate(S(false)));
        t.Observe(VynamicViewEvaluator.Evaluate(S(false)));
        Assert.Equal(["raise VynamicViewDown"], rec.Log);
        t.Observe(VynamicViewEvaluator.Evaluate(S(true)));
        Assert.Equal(["raise VynamicViewDown", "clear VynamicViewDown"], rec.Log);
    }

    [Fact]
    public void A_flapping_service_never_raises()
    {
        var rec = new Rec();
        var t = new VynamicViewTracker(2, rec);
        for (var i = 0; i < 10; i++)
        {
            t.Observe(VynamicViewEvaluator.Evaluate(S(i % 2 == 0)));
        }

        Assert.Empty(rec.Log);
    }

    [Fact]
    public void Version_outside_the_tested_range_raises_incompatible_but_not_down()
    {
        var rec = new Rec();
        var t = new VynamicViewTracker(1, rec);
        t.Observe(VynamicViewEvaluator.Evaluate(S(true, VersionVerdict.TooNew)));
        Assert.Equal(["raise VynamicViewIncompatible"], rec.Log);
    }

    [Fact]
    public void Not_configured_is_not_a_problem()
    {
        var r = VynamicViewEvaluator.Evaluate(null);
        Assert.False(r.Down);
        Assert.False(r.Incompatible);
    }
}
