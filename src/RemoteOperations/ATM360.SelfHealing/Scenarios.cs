using Atm360.RemoteOperations;
using Atm360.ServiceManagement;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.SelfHealing;

/// <summary>What the engine can observe. Each value is null when it cannot be read, and a null never counts as a problem.</summary>
public interface IHealingSignals
{
    double? OwnMemoryMegabytes();

    double? CpuPercent();

    double? SystemDriveFreePercent();

    /// <summary>True when the agent's connection to the server is working, false when it is not, null when not yet known.</summary>
    bool? ServerReachable();

    bool? NetworkAdapterUp();
}

/// <summary>Runs one allow-listed command handler. The key is "type:value" so site policy can allow one service and not another.</summary>
public sealed class CommandAction : IHealingAction
{
    private readonly ICommandHandler _handler;
    private readonly IReadOnlyDictionary<string, string> _parameters;

    public CommandAction(CommandCatalogue catalogue, CommandHandlerRegistry handlers, string type, string parameterName, string value, bool customerImpacting)
    {
        var def = catalogue.Find(type) ?? throw new ArgumentException($"'{type}' is not in the command catalogue.", nameof(type));
        if (def.Level > RiskLevel.Level2)
        {
            throw new ArgumentException($"'{type}' is Level 3 and cannot be a self-healing action.", nameof(type));
        }

        Key = $"{type}:{value}";
        if (ProhibitionGuard.Check(type, new Dictionary<string, string> { [parameterName] = value }).Blocked)
        {
            throw new ArgumentException($"'{Key}' is prohibited.", nameof(type));
        }

        _handler = handlers.Find(type) ?? throw new ArgumentException($"No handler is registered for '{type}'.", nameof(type));
        _parameters = new Dictionary<string, string> { [parameterName] = value };
        Level = def.Level;
        CustomerImpacting = customerImpacting;
    }

    public string Key { get; }

    public RiskLevel Level { get; }

    public bool CustomerImpacting { get; }

    public Task<HandlerResult> RunAsync(CancellationToken ct) =>
        _handler.HandleAsync(new HandlerContext(Guid.NewGuid(), Guid.NewGuid(), "self-healing", _parameters), ct);
}

/// <summary>
/// Deletes old files in ATM360's own configured directories, and only those. No recursion into other directories, no path from outside, and files newer than the cut-off
/// stay. This never touches journals, card, key or transaction files because it can only see directories the site configured for ATM360 logs and bundles.
/// </summary>
public sealed class CleanupAction(IReadOnlyList<string> directories, TimeSpan olderThan, TimeProvider time) : IHealingAction
{
    private static readonly string[] Patterns = ["*.log", "*.zip", "*.zip.enc", "*.tmp"];

    public string Key => "cleanup:own-files";

    public RiskLevel Level => RiskLevel.Level2;

    public bool CustomerImpacting => false;

    public Task<HandlerResult> RunAsync(CancellationToken ct)
    {
        var cutoff = time.GetUtcNow() - olderThan;
        long freed = 0;
        var count = 0;
        foreach (var dir in directories)
        {
            if (!Directory.Exists(dir) || !Atm360.Diagnostics.LogFileGuard.IsCollectable(Path.GetFileName(dir.TrimEnd('/', '\\')) + ".log"))
            {
                continue;
            }

            foreach (var pattern in Patterns)
            {
                foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Atm360.Diagnostics.LogFileGuard.IsCollectable(file))
                    {
                        continue;
                    }

                    var info = new FileInfo(file);
                    if (info.LinkTarget is not null || info.LastWriteTimeUtc >= cutoff.UtcDateTime)
                    {
                        continue;
                    }

                    try
                    {
                        var len = info.Length;
                        info.Delete();
                        freed += len;
                        count++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // in use or not ours to remove: leave it
                    }
                }
            }
        }

        return Task.FromResult(new HandlerResult(true, $"{count} old files removed, {freed / (1024 * 1024)} MB freed."));
    }
}

public static class BuiltInScenarios
{
    public static IReadOnlyList<HealingScenario> Create(SelfHealingOptions o, CommandCatalogue catalogue, CommandHandlerRegistry handlers, ServiceManager services, IHealingSignals signals, TimeProvider time)
    {
        var list = new List<HealingScenario>();

        foreach (var logical in o.WatchedServices)
        {
            var svc = logical;
            var impacting = svc == "XfsManager";
            list.Add(new HealingScenario($"ServiceStopped.{svc}", async ct =>
            {
                var st = await services.StateAsync(svc, ct);
                return new Detection(st == ServiceRunState.Stopped, $"{svc} is {st}.");
            }, [new CommandAction(catalogue, handlers, "services.restart", "service", svc, impacting)]));
        }

        list.Add(new HealingScenario("ServerUnreachable", _ =>
            Task.FromResult(new Detection(signals.ServerReachable() == false, "The agent cannot reach the server.")), []));

        list.Add(new HealingScenario("NetworkAdapterDown", _ =>
            Task.FromResult(new Detection(signals.NetworkAdapterUp() == false, "No network adapter is up.")), []));

        list.Add(new HealingScenario("MemoryHigh", _ =>
        {
            var m = signals.OwnMemoryMegabytes();
            return Task.FromResult(new Detection(m > o.MemoryThresholdMegabytes, $"The agent uses {m:0} MB, over {o.MemoryThresholdMegabytes} MB."));
        }, [new CommandAction(catalogue, handlers, "services.restart", "service", "Atm360Agent", false)]));

        list.Add(new HealingScenario("CpuSpike", _ =>
        {
            var c = signals.CpuPercent();
            return Task.FromResult(new Detection(c > o.CpuThresholdPercent, $"CPU is {c:0}%, over {o.CpuThresholdPercent}%."));
        }, []));

        list.Add(new HealingScenario("DiskLow", _ =>
        {
            var f = signals.SystemDriveFreePercent();
            return Task.FromResult(new Detection(f < o.DiskFreeThresholdPercent, $"Free disk is {f:0}%, under {o.DiskFreeThresholdPercent}%."));
        }, o.CleanupDirectories.Count == 0 ? [] : [new CleanupAction(o.CleanupDirectories, TimeSpan.FromDays(o.CleanupOlderThanDays), time)]));

        return list;
    }
}

public sealed class SelfHealingService(SelfHealingEngine engine, SelfHealingOptions options, ILogger<SelfHealingService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await engine.TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Self-healing tick failed; it will run again at the next interval.");
            }
        }
    }
}
