using Atm360.EventProcessing;
using Atm360.Monitoring;
using Atm360.Xfs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.Agent;

/// <summary>
/// Is the engine that produces and stores events working? Unhealthy when the processor is not running or has gone quiet. Degraded when the queue
/// is filling, or since the last check events were dropped, a journal write failed, or an event crashed a stage.
/// </summary>
public sealed class EventEngineHealthCheck(
    EventProcessor processor,
    EventProcessingMetrics metrics,
    EventQueue queue,
    EventProcessingOptions events,
    AgentOptions agent,
    AgentRuntimeInfo runtime,
    TimeProvider time) : IHealthCheck
{
    private long _dropped;
    private long _journalFailures;
    private long _poison;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var m = metrics.Snapshot();
        var data = new Dictionary<string, object>
        {
            ["queue_depth"] = queue.Depth,
            ["last_sequence"] = m.LastSequence,
            ["dropped_total"] = m.DroppedNormal + m.DroppedCritical,
            ["journal_failures_total"] = m.JournalFailures,
            ["poison_events_total"] = m.PoisonEvents,
        };

        var silent = time.GetUtcNow() - processor.LastActivityUtc;
        if (!processor.IsRunning)
        {
            if (time.GetUtcNow() - runtime.StartedUtc < agent.StartupGrace)
            {
                return Task.FromResult(HealthCheckResult.Degraded("The event processor is starting.", data: data));
            }

            return Task.FromResult(HealthCheckResult.Unhealthy("The event processor is not running.", data: data));
        }

        if (silent > agent.ProcessorStallAfter)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"The event processor has been silent for {silent.TotalSeconds:0} s.", data: data));
        }

        var problems = new List<string>();
        var capacity = events.NormalQueueCapacity + events.CriticalQueueCapacity;
        if (queue.Depth > capacity * agent.QueueDegradedFraction)
        {
            problems.Add($"queue is {queue.Depth} of {capacity}");
        }

        var dropped = m.DroppedNormal + m.DroppedCritical;
        var dDropped = dropped - Interlocked.Exchange(ref _dropped, dropped);
        var dJournal = m.JournalFailures - Interlocked.Exchange(ref _journalFailures, m.JournalFailures);
        var dPoison = m.PoisonEvents - Interlocked.Exchange(ref _poison, m.PoisonEvents);
        if (dDropped > 0)
        {
            problems.Add($"{dDropped} events dropped since the last check");
        }

        if (dJournal > 0)
        {
            problems.Add($"{dJournal} journal writes failed since the last check");
        }

        if (dPoison > 0)
        {
            problems.Add($"{dPoison} events crashed a pipeline stage since the last check");
        }

        return Task.FromResult(problems.Count == 0
            ? HealthCheckResult.Healthy("The event engine is running.", data)
            : HealthCheckResult.Degraded(string.Join("; ", problems), data: data));
    }
}

/// <summary>Can the agent see the devices? Unhealthy when every device is unreachable or misconfigured, Degraded when some are.</summary>
public sealed class DevicesHealthCheck(IDeviceStateReader devices) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var all = devices.GetAll();
        var data = new Dictionary<string, object> { ["devices"] = all.Count };
        if (all.Count == 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded("No devices are being monitored.", data: data));
        }

        var blind = all.Where(d => d.Link is DeviceLinkState.Unreachable or DeviceLinkState.Misconfigured).Select(d => d.DeviceId).ToList();
        var stale = all.Count(d => d.IsStale);
        data["blind"] = string.Join(',', blind);
        data["stale"] = stale;
        if (blind.Count == all.Count)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("No device can be read.", data: data));
        }

        // Connecting and Recovering mean "no successful read yet": they are not evidence that the device can be read, so they never count as Healthy.
        var pending = all.Count(d => d.Link is DeviceLinkState.Connecting or DeviceLinkState.Recovering);
        data["pending"] = pending;
        if (blind.Count > 0 || stale > 0)
        {
            var reasons = string.Join("; ", all.Where(d => d.Link is DeviceLinkState.Unreachable or DeviceLinkState.Misconfigured).Select(d => $"{d.DeviceId}: {d.LastError ?? "no reason recorded"}"));
            var tail = reasons.Length == 0 ? string.Empty : $" Reasons: {reasons}";
            return Task.FromResult(HealthCheckResult.Degraded($"{blind.Count} of {all.Count} devices cannot be read, {stale} are stale, {pending} have not been read yet.{tail}", data: data));
        }

        if (pending > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded($"{pending} of {all.Count} devices have not been read successfully yet.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy($"All {all.Count} devices are being read.", data));
    }
}

/// <summary>Is the CEN/XFS manager usable? Not available on this OS is Unhealthy; not started yet or watchdog trips is Degraded.</summary>
public sealed class XfsHealthCheck(IServiceProvider services, IDeviceStateReader devices) : IHealthCheck
{
    private long _trips;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        XfsManagerStatistics stats;
        try
        {
            stats = services.GetRequiredService<IXfsManager>().GetStatistics();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The CEN/XFS manager is not available: " + ex.Message));
        }

        var data = new Dictionary<string, object>
        {
            ["started"] = stats.Started,
            ["open_sessions"] = stats.OpenSessions,
            ["calls_failed"] = stats.CallsFailed,
            ["watchdog_trips"] = stats.WatchdogTrips,
        };
        var newTrips = stats.WatchdogTrips - Interlocked.Exchange(ref _trips, stats.WatchdogTrips);
        if (!stats.Started)
        {
            return Task.FromResult(devices.GetAll().Count == 0
                ? HealthCheckResult.Healthy("The XFS manager starts when the first device is opened.", data)
                : HealthCheckResult.Degraded("The XFS manager has not started although devices are configured.", data: data));
        }

        return Task.FromResult(newTrips > 0
            ? HealthCheckResult.Degraded($"{newTrips} XFS calls hung and were abandoned since the last check.", data: data)
            : HealthCheckResult.Healthy("The XFS manager is running.", data));
    }
}

public interface IFreeSpaceProvider
{
    long? FreeBytes(string path);
}

public sealed class DriveFreeSpaceProvider : IFreeSpaceProvider
{
    public long? FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Will the journal keep working? Degraded for a volatile (in-memory) journal or low disk; Unhealthy when the disk is nearly full.</summary>
public sealed class JournalStorageHealthCheck(IEventJournal journal, EventProcessingOptions events, AgentOptions agent, IFreeSpaceProvider disk) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (journal is InMemoryEventJournal)
        {
            return Task.FromResult(HealthCheckResult.Degraded("The journal is in memory. Events are lost when the agent restarts."));
        }

        var dir = events.JournalDirectory ?? agent.JournalDirectory;
        var free = disk.FreeBytes(dir);
        if (free is null)
        {
            return Task.FromResult(HealthCheckResult.Degraded("The free space on the journal volume could not be read."));
        }

        var data = new Dictionary<string, object> { ["free_bytes"] = free.Value, ["directory"] = dir };
        if (free < agent.DiskCriticalBytes)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Only {free / (1024 * 1024)} MB free on the journal volume.", data: data));
        }

        if (free < agent.DiskLowBytes)
        {
            return Task.FromResult(HealthCheckResult.Degraded($"{free / (1024 * 1024)} MB free on the journal volume.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy($"{free / (1024 * 1024)} MB free on the journal volume.", data));
    }
}

/// <summary>
/// Runs the health checks on a timer, keeps the latest report, and turns every change of the overall status into an Agent event so a fault in
/// the agent is visible in the same stream (and to the same alerting) as a fault in an ATM device.
/// </summary>
public sealed class AgentHealthMonitor(
    HealthCheckService checks,
    AgentOptions agent,
    AtmEventFactory factory,
    IEventSubmitter submitter,
    TimeProvider time,
    ILogger<AgentHealthMonitor>? logger = null) : BackgroundService, IAgentHealthState
{
    private HealthReport? _last;

    public HealthReport? Last => Volatile.Read(ref _last);

    public HealthStatus Overall => Last?.Status ?? HealthStatus.Degraded;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(agent.HealthCheckInterval, time);
        do
        {
            await RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        HealthReport report;
        try
        {
            report = await checks.CheckHealthAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Running the health checks failed.");
            return;
        }

        var previous = Interlocked.Exchange(ref _last, report);
        if (previous is not null && previous.Status == report.Status)
        {
            return;
        }

        var failing = report.Entries.Where(e => e.Value.Status != HealthStatus.Healthy).Select(e => $"{e.Key}: {e.Value.Description}").ToList();
        var severity = report.Status switch
        {
            HealthStatus.Unhealthy => Atm360.Monitoring.SeverityLevel.Major,
            HealthStatus.Degraded => Atm360.Monitoring.SeverityLevel.Warning,
            _ => Atm360.Monitoring.SeverityLevel.Info,
        };
        if (report.Status == HealthStatus.Healthy)
        {
            logger?.LogInformation("Agent health is Healthy.");
        }
        else
        {
            logger?.LogWarning("Agent health is {Status}. {Problems}", report.Status, string.Join(" | ", failing));
        }

        submitter.Submit(factory.Create(
            agent.EffectiveAgentId,
            EventClass.Agent,
            EventTypes.AgentHealthChanged,
            severity,
            time.GetUtcNow(),
            attributes:
            [
                new("previous", previous?.Status.ToString() ?? "None"),
                new("current", report.Status.ToString()),
                new("detail", string.Join(" | ", failing)),
            ]));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
