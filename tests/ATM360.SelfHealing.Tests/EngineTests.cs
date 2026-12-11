using Atm360.RemoteOperations;
using Atm360.SelfHealing;
using Atm360.ServiceManagement;

namespace Atm360.SelfHealing.Tests;

internal sealed class Clock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan t) => _now += t;
}

internal sealed class Sink : IHealingReporter
{
    public List<HealingEvent> Events { get; } = [];

    public void Report(HealingEvent e) => Events.Add(e);

    public IEnumerable<HealingEventKind> Kinds => Events.Select(e => e.Kind);
}

internal sealed class Act(string key, Func<HandlerResult> run, bool impacting = false, RiskLevel level = RiskLevel.Level2) : IHealingAction
{
    public int Runs { get; private set; }

    public string Key => key;

    public RiskLevel Level => level;

    public bool CustomerImpacting => impacting;

    public Task<HandlerResult> RunAsync(CancellationToken ct)
    {
        Runs++;
        return Task.FromResult(run());
    }
}

internal sealed class Gate(IdleState s) : IIdleGate
{
    public IdleState State { get; set; } = s;

    public Task<IdleState> GetAsync(CancellationToken ct) => Task.FromResult(State);
}

public class EngineTests
{
    private sealed class Rig
    {
        public Clock Time { get; } = new();

        public Sink Sink { get; } = new();

        public bool Active { get; set; } = true;

        public SelfHealingOptions Options { get; } = new() { Enabled = true, Debounce = TimeSpan.FromSeconds(60), VerifyAfter = TimeSpan.FromSeconds(45), Cooldown = TimeSpan.FromMinutes(10), MaxAttemptsPerEpisode = 2, MaxActionsPerHour = 4 };

        public SelfHealingEngine Engine { get; private set; } = null!;

        public Rig Build(IHealingAction? action, IIdleGate? gate = null, string allow = "svc:a")
        {
            if (allow.Length > 0)
            {
                Options.AllowedAutoActions.Add(allow);
            }

            var s = new HealingScenario("S", _ => Task.FromResult(new Detection(Active, "detail")), action is null ? [] : [action]);
            Engine = new SelfHealingEngine(Options, [s], gate ?? new Gate(IdleState.Idle), Sink, Time);
            return this;
        }

        public async Task TickAsync(int seconds = 0)
        {
            Time.Advance(TimeSpan.FromSeconds(seconds));
            await Engine.TickAsync(default);
        }
    }

    [Fact]
    public async Task Detect_debounce_act_verify_recover()
    {
        var act = new Act("svc:a", () => new HandlerResult(true, "ok"));
        var r = new Rig().Build(act);
        await r.TickAsync();
        Assert.Equal(HealingState.Detected, r.Engine.StateOf("S"));
        await r.TickAsync(30);
        Assert.Equal(0, act.Runs);   // still inside the debounce
        await r.TickAsync(31);
        Assert.Equal(1, act.Runs);
        Assert.Equal(HealingState.Verifying, r.Engine.StateOf("S"));
        r.Active = false;
        await r.TickAsync(10);
        Assert.Equal(HealingState.Idle, r.Engine.StateOf("S"));
        Assert.Equal([HealingEventKind.Detected, HealingEventKind.ActionStarted, HealingEventKind.ActionSucceeded, HealingEventKind.Recovered], r.Sink.Kinds);
    }

    [Fact]
    public async Task A_flap_inside_the_debounce_does_nothing()
    {
        var act = new Act("svc:a", () => new HandlerResult(true));
        var r = new Rig().Build(act);
        await r.TickAsync();
        r.Active = false;
        await r.TickAsync(20);
        Assert.Equal(HealingState.Idle, r.Engine.StateOf("S"));
        Assert.Equal(0, act.Runs);
    }

    [Fact]
    public async Task Site_policy_that_does_not_list_the_action_means_escalation_not_action()
    {
        var act = new Act("svc:a", () => new HandlerResult(true));
        var r = new Rig().Build(act, allow: string.Empty);
        await r.TickAsync();
        await r.TickAsync(61);
        Assert.Equal(0, act.Runs);
        Assert.Equal(HealingState.Escalated, r.Engine.StateOf("S"));
        Assert.Contains(HealingEventKind.Escalated, r.Sink.Kinds);
    }

    [Fact]
    public async Task A_scenario_with_no_action_escalates_once_and_stays_quiet()
    {
        var r = new Rig().Build(null);
        await r.TickAsync();
        await r.TickAsync(61);
        await r.TickAsync(300);
        await r.TickAsync(300);
        Assert.Single(r.Sink.Events, e => e.Kind == HealingEventKind.Escalated);
    }

    [Fact]
    public async Task Failed_verification_cools_down_then_retries_then_escalates_after_the_attempt_limit()
    {
        var act = new Act("svc:a", () => new HandlerResult(true));
        var r = new Rig().Build(act);
        await r.TickAsync();
        await r.TickAsync(61);          // attempt 1
        await r.TickAsync(46);          // verify fails
        Assert.Equal(HealingState.CoolingDown, r.Engine.StateOf("S"));
        await r.TickAsync(300);         // still cooling
        Assert.Equal(1, act.Runs);
        await r.TickAsync(301);         // attempt 2
        Assert.Equal(2, act.Runs);
        await r.TickAsync(46);
        await r.TickAsync(601);         // cooldown over: limit reached
        Assert.Equal(2, act.Runs);
        Assert.Equal(HealingState.Escalated, r.Engine.StateOf("S"));
    }

    [Fact]
    public async Task A_failed_action_is_reported_and_backs_off()
    {
        var act = new Act("svc:a", () => new HandlerResult(false, Error: "boom"));
        var r = new Rig().Build(act);
        await r.TickAsync();
        await r.TickAsync(61);
        Assert.Contains(HealingEventKind.ActionFailed, r.Sink.Kinds);
        Assert.Equal(HealingState.CoolingDown, r.Engine.StateOf("S"));
    }

    [Fact]
    public async Task An_action_that_throws_is_a_failure_not_a_crash()
    {
        var act = new Act("svc:a", () => throw new InvalidOperationException("x"));
        var r = new Rig().Build(act);
        await r.TickAsync();
        await r.TickAsync(61);
        Assert.Equal(HealingState.CoolingDown, r.Engine.StateOf("S"));
    }

    [Fact]
    public async Task The_kill_switch_stops_everything()
    {
        var act = new Act("svc:a", () => new HandlerResult(true));
        var r = new Rig().Build(act);
        r.Options.KillSwitch = true;
        await r.TickAsync();
        await r.TickAsync(120);
        Assert.Equal(0, act.Runs);
        Assert.Empty(r.Sink.Events);
    }

    [Fact]
    public async Task The_kill_switch_file_stops_everything_and_removing_it_resumes()
    {
        var file = Path.Combine(Path.GetTempPath(), "atm360-kill-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "x");
        try
        {
            var act = new Act("svc:a", () => new HandlerResult(true));
            var r = new Rig();
            r.Options.KillSwitchFile = file;
            r.Build(act);
            await r.TickAsync();
            Assert.Equal(HealingState.Idle, r.Engine.StateOf("S"));
            File.Delete(file);
            await r.TickAsync();
            Assert.Equal(HealingState.Detected, r.Engine.StateOf("S"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Disabled_engine_does_nothing()
    {
        var r = new Rig().Build(new Act("svc:a", () => new HandlerResult(true)));
        r.Options.Enabled = false;
        await r.TickAsync();
        Assert.Empty(r.Sink.Events);
    }

    [Fact]
    public async Task Customer_impacting_action_needs_a_confirmed_idle_atm()
    {
        var act = new Act("svc:a", () => new HandlerResult(true), impacting: true);
        var gate = new Gate(IdleState.Unknown);
        var r = new Rig().Build(act, gate);
        await r.TickAsync();
        await r.TickAsync(61);
        Assert.Equal(0, act.Runs);
        Assert.Equal(HealingState.Escalated, r.Engine.StateOf("S"));
    }

    [Fact]
    public async Task Busy_atm_defers_without_escalating_and_acts_when_idle()
    {
        var act = new Act("svc:a", () => new HandlerResult(true), impacting: true);
        var gate = new Gate(IdleState.Busy);
        var r = new Rig().Build(act, gate);
        await r.TickAsync();
        await r.TickAsync(61);
        await r.TickAsync(30);
        Assert.Equal(0, act.Runs);
        Assert.Single(r.Sink.Events, e => e.Kind == HealingEventKind.Deferred);
        gate.State = IdleState.Idle;
        await r.TickAsync(30);
        Assert.Equal(1, act.Runs);
    }

    [Fact]
    public async Task The_default_idle_gate_never_says_idle()
    {
        Assert.Equal(IdleState.Unknown, await new UnknownIdleGate().GetAsync(default));
    }

    [Fact]
    public async Task Hourly_budget_is_shared_across_scenarios()
    {
        var clock = new Clock();
        var sink = new Sink();
        var o = new SelfHealingOptions { Enabled = true, Debounce = TimeSpan.Zero, VerifyAfter = TimeSpan.FromSeconds(1), Cooldown = TimeSpan.Zero, MaxAttemptsPerEpisode = 5, MaxActionsPerHour = 2, AllowedAutoActions = ["svc:a", "svc:b", "svc:c"] };
        var a = new Act("svc:a", () => new HandlerResult(true));
        var b = new Act("svc:b", () => new HandlerResult(true));
        var c = new Act("svc:c", () => new HandlerResult(true));
        var e = new SelfHealingEngine(o, [S("A", a), S("B", b), S("C", c)], new Gate(IdleState.Idle), sink, clock);
        await e.TickAsync(default);   // detected
        await e.TickAsync(default);   // A and B act, C hits the limit
        Assert.Equal(1, a.Runs);
        Assert.Equal(1, b.Runs);
        Assert.Equal(0, c.Runs);
        Assert.Equal(HealingState.Escalated, e.StateOf("C"));

        static HealingScenario S(string n, Act act) => new(n, _ => Task.FromResult(new Detection(true, "d")), [act]);
    }

    [Fact]
    public async Task A_level_three_action_is_never_run_even_if_listed()
    {
        var act = new Act("middleware.restart:x", () => new HandlerResult(true), level: RiskLevel.Level3);
        var r = new Rig().Build(act, allow: "middleware.restart:x");
        await r.TickAsync();
        await r.TickAsync(61);
        Assert.Equal(0, act.Runs);
        Assert.Equal(HealingState.Escalated, r.Engine.StateOf("S"));
    }

    [Fact]
    public async Task A_broken_detector_takes_no_action()
    {
        var act = new Act("svc:a", () => new HandlerResult(true));
        var o = new SelfHealingOptions { Enabled = true, Debounce = TimeSpan.Zero, AllowedAutoActions = ["svc:a"] };
        var s = new HealingScenario("S", _ => throw new IOException("x"), [act]);
        var e = new SelfHealingEngine(o, [s], new Gate(IdleState.Idle), new Sink(), new Clock());
        await e.TickAsync(default);
        await e.TickAsync(default);
        Assert.Equal(0, act.Runs);
    }

    [Fact]
    public async Task Recovery_after_escalation_is_reported_and_resets()
    {
        var r = new Rig().Build(null);
        await r.TickAsync();
        await r.TickAsync(61);
        r.Active = false;
        await r.TickAsync(10);
        Assert.Equal(HealingState.Idle, r.Engine.StateOf("S"));
        Assert.Equal(HealingEventKind.Recovered, r.Sink.Events[^1].Kind);
    }
}
