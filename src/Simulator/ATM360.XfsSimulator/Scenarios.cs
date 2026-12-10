using Atm360.Devices;
using Atm360.Monitoring;

namespace Atm360.XfsSimulator;

public enum ScenarioAction
{
    Inject,
    Clear,
    Dispense,
    Replenish,
}

public sealed record ScenarioStep(TimeSpan At, ScenarioAction Action, SimFault? Fault = null, DeviceClass? Target = null, int Notes = 0);

/// <summary>What the simulated ATM itself must show at a moment in the scenario (checked in the simulator; the server-side check is separate).</summary>
public sealed record Checkpoint(TimeSpan At, string Label, OperationalState? Operational = null, IReadOnlyList<string>? ActiveConditions = null, bool? Silent = null);

public sealed record Scenario(string Name, string Description, IReadOnlyList<ScenarioStep> Steps, IReadOnlyList<Checkpoint> Checkpoints)
{
    public TimeSpan Duration => Steps.Select(s => s.At).Concat(Checkpoints.Select(c => c.At)).DefaultIfEmpty().Max();
}

public sealed record CheckpointResult(string Label, bool Passed, string Detail);

public sealed record ScenarioReport(string Scenario, string TerminalId, IReadOnlyList<CheckpointResult> Checkpoints, long EventsProduced)
{
    public bool Passed => Checkpoints.All(c => c.Passed);
}

public static class Scenarios
{
    private static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);

    private static Scenario Simple(string name, string text, SimFault fault, OperationalState during, string[] conditions, DeviceClass? target = null) => new(
        name,
        text,
        [new(M(1), ScenarioAction.Inject, fault, target), new(M(10), ScenarioAction.Clear, fault, target)],
        [
            new(M(0), "healthy before", OperationalState.InService, []),
            new(M(5), "fault visible", during, conditions),
            new(M(12), "recovered", OperationalState.InService, []),
        ]);

    public static IReadOnlyList<Scenario> BuiltIn { get; } =
    [
        Simple("cash-low", "A cassette falls to its low threshold, then is replenished.", SimFault.CashLow, OperationalState.Degraded, ["CashLow"]),
        Simple("cash-empty", "A cassette runs empty, then is replenished.", SimFault.CashEmpty, OperationalState.Degraded, ["CashEmpty"]),
        Simple("cassette-removed", "A cassette is pulled out, then put back.", SimFault.CassetteRemoved, OperationalState.Degraded, ["MechanicalError"]),
        Simple("printer-low", "Receipt paper runs low, then is replaced.", SimFault.PrinterPaperLow, OperationalState.Degraded, ["PaperLow"]),
        Simple("printer-empty", "Receipt paper runs out, then is replaced.", SimFault.PrinterPaperOut, OperationalState.Degraded, ["PaperOut"]),
        Simple("printer-jam", "The receipt printer jams, then is cleared.", SimFault.PrinterJam, OperationalState.Degraded, ["MechanicalError"]),
        Simple("card-jam", "A card jams in the reader, then is cleared.", SimFault.CardJam, OperationalState.Degraded, ["MechanicalError"]),
        Simple("safe-door-open", "The safe door is opened, then closed.", SimFault.SafeDoorOpen, OperationalState.Degraded, ["SafeOpen"]),
        Simple("cabinet-door-open", "The cabinet door is opened, then closed.", SimFault.CabinetDoorOpen, OperationalState.Degraded, ["DoorOpen"]),
        Simple("high-temperature", "The heat sensor trips, then clears.", SimFault.HighTemperature, OperationalState.Degraded, ["Warning"]),
        Simple("tamper", "The tamper sensor trips, then is reset by a technician.", SimFault.Tamper, OperationalState.OutOfService, ["Tamper"]),
        Simple("xfs-manager-unavailable", "The XFS manager stops, then is restarted.", SimFault.XfsManagerUnavailable, OperationalState.Degraded, ["Unreachable"]),
        new("ups-power-failure", "Mains fails, the UPS carries the ATM for a while, then runs out and the ATM goes dark until power returns.",
            [
                new(M(1), ScenarioAction.Inject, SimFault.UpsPowerFailure),
                new(M(6), ScenarioAction.Inject, SimFault.PowerLoss),
                new(M(20), ScenarioAction.Clear, SimFault.PowerLoss),
                new(M(20), ScenarioAction.Clear, SimFault.UpsPowerFailure),
            ],
            [
                new(M(0), "healthy before", OperationalState.InService, []),
                new(M(3), "on battery", OperationalState.Degraded, ["Warning"]),
                new(M(10), "dark", Silent: true),
                new(M(22), "back", OperationalState.InService, [], Silent: false),
            ]),
        new("network-failure", "The link to the server drops for ten minutes. The ATM keeps working and buffers its events, then replays them.",
            [
                new(M(1), ScenarioAction.Inject, SimFault.NetworkFailure),
                new(M(2), ScenarioAction.Inject, SimFault.CashLow),
                new(M(11), ScenarioAction.Clear, SimFault.NetworkFailure),
            ],
            [
                new(M(0), "healthy before", OperationalState.InService, []),
                new(M(5), "silent but fault buffered", OperationalState.Degraded, ["CashLow"], Silent: true),
                new(M(12), "delivering again", OperationalState.Degraded, ["CashLow"], Silent: false),
            ]),
        new("cash-run-down", "Customers draw cash until a cassette is low and then empty; the ATM is then replenished.",
            [
                new(M(1), ScenarioAction.Dispense, Notes: 1400),
                new(M(2), ScenarioAction.Dispense, Notes: 300),
                new(M(30), ScenarioAction.Replenish),
            ],
            [
                new(M(0), "healthy before", OperationalState.InService, []),
                new(M(1.5), "low", OperationalState.Degraded, ["CashLow"]),
                new(M(10), "empty", OperationalState.Degraded, ["CashEmpty"]),
                new(M(31), "replenished", OperationalState.InService, []),
            ]),
    ];

    public static Scenario Find(string name) => BuiltIn.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException($"No scenario named '{name}'.");
}

/// <summary>Plays a scenario. With a <see cref="ManualClock"/> time jumps (tests); live it waits in real time, divided by a speed factor.</summary>
public static class ScenarioRunner
{
    public static Task<ScenarioReport> RunAsync(SimAtm atm, Scenario scenario, ManualClock clock, Func<SimAtm, Task>? deliver = null, CancellationToken ct = default)
    {
        var origin = clock.UtcNow;
        return RunCoreAsync(atm, scenario, offset =>
        {
            var target = origin + offset;
            if (target > clock.UtcNow)
            {
                clock.Advance(target - clock.UtcNow);
            }

            return Task.CompletedTask;
        }, deliver, ct);
    }

    /// <summary>Real time, <paramref name="speed"/> times faster than the scenario's own timings. Events carry the real clock's time.</summary>
    public static Task<ScenarioReport> RunLiveAsync(SimAtm atm, Scenario scenario, double speed, Func<SimAtm, Task>? deliver = null, CancellationToken ct = default)
    {
        if (speed is <= 0 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(speed), "Speed must be above 0 and at most 10000.");
        }

        var started = DateTimeOffset.UtcNow;
        return RunCoreAsync(atm, scenario, async offset =>
        {
            var wait = TimeSpan.FromTicks((long)(offset.Ticks / speed)) - (DateTimeOffset.UtcNow - started);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct);
            }
        }, deliver, ct);
    }

    private static async Task<ScenarioReport> RunCoreAsync(SimAtm atm, Scenario scenario, Func<TimeSpan, Task> waitUntil, Func<SimAtm, Task>? deliver, CancellationToken ct)
    {
        var timeline = scenario.Steps.Select(s => (s.At, Order: 0, Step: (ScenarioStep?)s, Check: (Checkpoint?)null))
            .Concat(scenario.Checkpoints.Select(c => (c.At, Order: 1, Step: (ScenarioStep?)null, Check: (Checkpoint?)c)))
            .OrderBy(x => x.At).ThenBy(x => x.Order).ToList();
        var results = new List<CheckpointResult>();
        foreach (var item in timeline)
        {
            ct.ThrowIfCancellationRequested();
            await waitUntil(item.At);
            if (item.Step is { } s)
            {
                Apply(atm, s);
                if (deliver is not null)
                {
                    await deliver(atm);
                }
            }
            else if (item.Check is { } c)
            {
                if (deliver is not null)
                {
                    await deliver(atm);
                }

                results.Add(Evaluate(atm, c));
            }
        }

        return new ScenarioReport(scenario.Name, atm.TerminalId, results, atm.EventsProduced);
    }

    private static void Apply(SimAtm atm, ScenarioStep s)
    {
        switch (s.Action)
        {
            case ScenarioAction.Inject:
                atm.Inject(s.Fault!.Value, s.Target);
                break;
            case ScenarioAction.Clear:
                atm.Clear(s.Fault!.Value);
                break;
            case ScenarioAction.Dispense:
                atm.Dispense(s.Notes);
                break;
            default:
                atm.Replenish();
                break;
        }
    }

    private static CheckpointResult Evaluate(SimAtm atm, Checkpoint c)
    {
        var problems = new List<string>();
        if (c.Operational is { } op && atm.Operational != op)
        {
            problems.Add($"operational is {atm.Operational}, expected {op}");
        }

        if (c.ActiveConditions is { } want)
        {
            var have = atm.ExpectedConditions().Values.SelectMany(x => x).Distinct().Order(StringComparer.Ordinal).ToList();
            var missing = want.Where(w => !have.Contains(w)).ToList();
            var extra = have.Where(h => !want.Contains(h)).ToList();
            if (missing.Count > 0 || extra.Count > 0)
            {
                problems.Add($"conditions are [{string.Join(",", have)}], expected [{string.Join(",", want.Order(StringComparer.Ordinal))}]");
            }
        }

        if (c.Silent is { } silent && (atm.PoweredOff || atm.NetworkDown) != silent)
        {
            problems.Add(silent ? "the ATM is still reporting" : "the ATM is still silent");
        }

        return new CheckpointResult(c.Label, problems.Count == 0, problems.Count == 0 ? "ok" : string.Join("; ", problems));
    }
}
