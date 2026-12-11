using Atm360.RemoteOperations;

namespace Atm360.SelfHealing;

public enum HealingState
{
    Idle,
    Detected,
    Verifying,
    CoolingDown,
    Escalated,
}

public enum IdleState
{
    Unknown,
    Idle,
    Busy,
}

/// <summary>Tells the engine whether the ATM is out of service for customers. Unknown must be the answer whenever the host cannot tell: an action that could interrupt a customer never runs on a guess.</summary>
public interface IIdleGate
{
    Task<IdleState> GetAsync(CancellationToken ct);
}

public sealed class UnknownIdleGate : IIdleGate
{
    public Task<IdleState> GetAsync(CancellationToken ct) => Task.FromResult(IdleState.Unknown);
}

public interface IHealingAction
{
    /// <summary>Stable key matched against site policy, such as "services.restart:Atm360Worker" or "cleanup:own-files".</summary>
    string Key { get; }

    RiskLevel Level { get; }

    /// <summary>True when running it could interrupt a customer session. Needs the idle gate to say Idle.</summary>
    bool CustomerImpacting { get; }

    Task<HandlerResult> RunAsync(CancellationToken ct);
}

public sealed record Detection(bool Active, string Detail);

public sealed record HealingScenario(string Name, Func<CancellationToken, Task<Detection>> Detect, IReadOnlyList<IHealingAction> Actions);

public enum HealingEventKind
{
    Detected,
    ActionStarted,
    ActionSucceeded,
    ActionFailed,
    Deferred,
    Escalated,
    Recovered,
}

public sealed record HealingEvent(string Scenario, HealingEventKind Kind, string Detail, DateTimeOffset AtUtc);

/// <summary>Where healing activity goes. The agent host turns these into journal events, so they reach the server over the normal, authenticated pipeline.</summary>
public interface IHealingReporter
{
    void Report(HealingEvent e);
}

public sealed class SelfHealingOptions
{
    public const string SectionName = "RemoteOperations:Agent:SelfHealing";

    public bool Enabled { get; set; }

    /// <summary>Stops all automatic action at once. Reloaded config or the kill switch file both work.</summary>
    public bool KillSwitch { get; set; }

    /// <summary>If this file exists the engine takes no action. An engineer on site can create it without a configuration change.</summary>
    public string? KillSwitchFile { get; set; }

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan VerifyAfter { get; set; } = TimeSpan.FromSeconds(45);

    public TimeSpan Cooldown { get; set; } = TimeSpan.FromMinutes(10);

    public int MaxAttemptsPerEpisode { get; set; } = 2;

    public int MaxActionsPerHour { get; set; } = 4;

    /// <summary>Site policy: the only actions that may run without a person. Empty means nothing runs automatically and every scenario escalates. Entries are action keys.</summary>
    public List<string> AllowedAutoActions { get; set; } = [];

    /// <summary>Logical managed services to watch for "stopped".</summary>
    public List<string> WatchedServices { get; set; } = [];

    public int MemoryThresholdMegabytes { get; set; } = 1500;

    public int CpuThresholdPercent { get; set; } = 95;

    public int DiskFreeThresholdPercent { get; set; } = 10;

    /// <summary>ATM360's own directories (logs, bundles) that may be cleaned. Nothing else is ever touched.</summary>
    public List<string> CleanupDirectories { get; set; } = [];

    public int CleanupOlderThanDays { get; set; } = 14;

    public IReadOnlyList<string> Validate(CommandCatalogue catalogue)
    {
        var e = new List<string>();
        if (!Enabled)
        {
            return e;
        }

        foreach (var key in AllowedAutoActions)
        {
            var type = key.Split(':', 2)[0];
            if (type == "cleanup")
            {
                continue;
            }

            var def = catalogue.Find(type);
            if (def is null)
            {
                e.Add($"SelfHealing:AllowedAutoActions '{key}' is not in the command catalogue.");
            }
            else if (def.Level > RiskLevel.Level2)
            {
                e.Add($"SelfHealing:AllowedAutoActions '{key}' is Level 3. Middleware and the ATM application are never restarted automatically.");
            }

            if (ProhibitionGuard.CheckText(key).Blocked)
            {
                e.Add($"SelfHealing:AllowedAutoActions '{key}' names a prohibited capability.");
            }
        }

        foreach (var s in WatchedServices)
        {
            if (!CommandCatalogue.ManagedServices.Contains(s))
            {
                e.Add($"SelfHealing:WatchedServices '{s}' is not a managed service.");
            }
        }

        if (MaxAttemptsPerEpisode < 1 || MaxActionsPerHour < 1 || Interval <= TimeSpan.Zero)
        {
            e.Add("SelfHealing limits must be positive.");
        }

        return e;
    }
}

/// <summary>
/// The decision loop. One <see cref="TickAsync"/> evaluates every scenario once. Per scenario: Idle, then Detected (debounce), then act if site policy allows, then Verifying;
/// still active after the verify delay counts as a failed attempt, followed by cooldown; after too many attempts or a spent hourly budget the scenario is Escalated and
/// nothing more is done until the condition clears. Nothing here can raise a prohibited command: actions are checked on construction against the catalogue and guard.
/// </summary>
public sealed class SelfHealingEngine(SelfHealingOptions options, IReadOnlyList<HealingScenario> scenarios, IIdleGate idle, IHealingReporter reporter, TimeProvider time)
{
    private readonly Dictionary<string, Track> _tracks = scenarios.ToDictionary(s => s.Name, _ => new Track(), StringComparer.Ordinal);
    private readonly List<DateTimeOffset> _actionTimes = [];

    private sealed class Track
    {
        public HealingState State;
        public DateTimeOffset Since;
        public DateTimeOffset VerifyAt;
        public DateTimeOffset NextAttemptAt;
        public int Attempts;
        public bool DeferredReported;
    }

    public HealingState StateOf(string scenario) => _tracks[scenario].State;

    public bool Halted => options.KillSwitch || (options.KillSwitchFile is { Length: > 0 } f && File.Exists(f));

    public async Task TickAsync(CancellationToken ct)
    {
        if (!options.Enabled || Halted)
        {
            return;
        }

        foreach (var s in scenarios)
        {
            ct.ThrowIfCancellationRequested();
            await StepAsync(s, _tracks[s.Name], ct);
        }
    }

    private async Task StepAsync(HealingScenario s, Track t, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        Detection d;
        try
        {
            d = await s.Detect(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;   // a broken detector must not trigger an action
        }

        switch (t.State)
        {
            case HealingState.Idle:
                if (d.Active)
                {
                    t.State = HealingState.Detected;
                    t.Since = now;
                    t.DeferredReported = false;
                    Report(s, HealingEventKind.Detected, d.Detail, now);
                }

                break;

            case HealingState.Detected:
                if (!d.Active)
                {
                    Reset(t);   // cleared during the debounce: a flap, no action, no noise
                }
                else if (now - t.Since >= options.Debounce)
                {
                    await TryActAsync(s, t, d, now, ct);
                }

                break;

            case HealingState.Verifying:
                if (!d.Active)
                {
                    Report(s, HealingEventKind.Recovered, "Verified: the condition has cleared after the action.", now);
                    Reset(t);
                }
                else if (now >= t.VerifyAt)
                {
                    t.State = HealingState.CoolingDown;
                    t.NextAttemptAt = now + options.Cooldown;
                    Report(s, HealingEventKind.ActionFailed, "The condition is still present after the action.", now);
                }

                break;

            case HealingState.CoolingDown:
                if (!d.Active)
                {
                    Report(s, HealingEventKind.Recovered, "The condition cleared during cooldown.", now);
                    Reset(t);
                }
                else if (now >= t.NextAttemptAt)
                {
                    await TryActAsync(s, t, d, now, ct);
                }

                break;

            case HealingState.Escalated:
                if (!d.Active)
                {
                    Report(s, HealingEventKind.Recovered, "The condition cleared after escalation.", now);
                    Reset(t);
                }

                break;
        }
    }

    private async Task TryActAsync(HealingScenario s, Track t, Detection d, DateTimeOffset now, CancellationToken ct)
    {
        _actionTimes.RemoveAll(a => now - a > TimeSpan.FromHours(1));
        var action = s.Actions.FirstOrDefault(a => options.AllowedAutoActions.Contains(a.Key, StringComparer.Ordinal));
        if (action is null)
        {
            Escalate(s, t, s.Actions.Count == 0 ? $"No automatic action exists for this condition. {d.Detail}" : $"Site policy does not allow an automatic action. {d.Detail}", now);
            return;
        }

        if (action.Level > RiskLevel.Level2 || ProhibitionGuard.CheckText(action.Key).Blocked)
        {
            Escalate(s, t, $"Action {action.Key} is not permitted automatically.", now);
            return;
        }

        if (t.Attempts >= options.MaxAttemptsPerEpisode)
        {
            Escalate(s, t, $"{t.Attempts} automatic attempts did not clear the condition. {d.Detail}", now);
            return;
        }

        if (_actionTimes.Count >= options.MaxActionsPerHour)
        {
            Escalate(s, t, $"The hourly limit of {options.MaxActionsPerHour} automatic actions is spent. {d.Detail}", now);
            return;
        }

        if (action.CustomerImpacting)
        {
            var state = await idle.GetAsync(ct);
            if (state == IdleState.Unknown)
            {
                Escalate(s, t, $"{action.Key} could interrupt a customer and the ATM state cannot be confirmed, so it was not run. {d.Detail}", now);
                return;
            }

            if (state == IdleState.Busy)
            {
                if (!t.DeferredReported)
                {
                    t.DeferredReported = true;
                    Report(s, HealingEventKind.Deferred, $"{action.Key} is waiting for the ATM to be idle.", now);
                }

                return;
            }
        }

        Report(s, HealingEventKind.ActionStarted, action.Key, now);
        t.Attempts++;
        _actionTimes.Add(now);
        HandlerResult r;
        try
        {
            r = await action.RunAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            r = new HandlerResult(false, Error: ex.GetType().Name + ": " + ex.Message);
        }

        var after = time.GetUtcNow();
        if (r.Success)
        {
            Report(s, HealingEventKind.ActionSucceeded, $"{action.Key}: {r.Summary}", after);
            t.State = HealingState.Verifying;
            t.VerifyAt = after + options.VerifyAfter;
        }
        else
        {
            Report(s, HealingEventKind.ActionFailed, $"{action.Key}: {r.Error}", after);
            t.State = HealingState.CoolingDown;
            t.NextAttemptAt = after + options.Cooldown;
        }
    }

    private void Escalate(HealingScenario s, Track t, string detail, DateTimeOffset now)
    {
        t.State = HealingState.Escalated;
        Report(s, HealingEventKind.Escalated, detail, now);
    }

    private static void Reset(Track t)
    {
        t.State = HealingState.Idle;
        t.Attempts = 0;
        t.DeferredReported = false;
    }

    private void Report(HealingScenario s, HealingEventKind kind, string detail, DateTimeOffset at) => reporter.Report(new HealingEvent(s.Name, kind, detail, at));
}
