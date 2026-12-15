using Atm360.EventProcessing;
using Atm360.Monitoring;
using Atm360.Xfs;
using Microsoft.Extensions.DependencyInjection;

namespace Atm360.Agent;

public sealed record DeviceSummary(int Total, int Connecting, int Connected, int Recovering, int Unreachable, int Misconfigured, int Stale);

public sealed record EventEngineSummary(
    bool ProcessorRunning,
    DateTimeOffset ProcessorLastActivityUtc,
    int QueueDepth,
    long LastSequence,
    long Received,
    long Published,
    long Dropped,
    long JournalFailures,
    long PoisonEvents,
    bool DurableJournal);

public sealed record XfsSummary(bool Started, int OpenSessions, long CallsFailed, long WatchdogTrips, int RegisteredSessions = 0, long EventsReceived = 0, DateTimeOffset? LastEventUtc = null);

/// <summary>
/// What the agent has actually proved about the hardware side, kept apart from "the process is alive". Nothing here is inferred from the service
/// running: a count is a count of devices whose last read succeeded, and a null time means it has not happened (yet).
/// </summary>
public sealed record AgentDiagnostics(
    bool AgentRunning,
    bool XfsManagerConnected,
    int ConfiguredDevices,
    int ConnectedDevices,
    int PendingDevices,
    int FailedDevices,
    IReadOnlyList<string> FailedDeviceIds,
    DateTimeOffset? LastSuccessfulStatusRead,
    int RegisteredEventSubscriptions,
    DateTimeOffset? LastEventReceived,
    string HealthStatus,
    string HealthReason,
    string MonitoringLevel,
    IReadOnlyDictionary<string, string>? FailedDeviceReasons = null);

/// <summary>Point-in-time description of the agent. Written to the heartbeat file and, in Phase 9, served by the API.</summary>
public sealed record AgentStatus
{
    public required string AgentId { get; init; }

    public required string Version { get; init; }

    public required int ProcessId { get; init; }

    /// <summary>Running while alive. A heartbeat file that still says Running at the next start means the previous run did not stop cleanly.</summary>
    public required string State { get; init; }

    public required DateTimeOffset StartedUtc { get; init; }

    public required DateTimeOffset UpdatedUtc { get; init; }

    public double UptimeSeconds => Math.Max(0, (UpdatedUtc - StartedUtc).TotalSeconds);

    public string Health { get; init; } = "Unknown";

    public required DeviceSummary Devices { get; init; }

    public required EventEngineSummary Events { get; init; }

    public XfsSummary? Xfs { get; init; }

    /// <summary>Separates process liveness (State) from hardware monitoring (devices, XFS, events). Level 1 and level 2 of the installation verification read this.</summary>
    public AgentDiagnostics? Diagnostics { get; init; }
}

public interface IAgentStatusProvider
{
    AgentStatus GetStatus(string state = "Running");
}

public interface IAgentHealthState
{
    Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport? Last { get; }

    Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus Overall { get; }
}

public sealed class AgentStatusProvider(
    AgentOptions agent,
    AgentRuntimeInfo runtime,
    IDeviceStateReader devices,
    EventProcessor processor,
    EventProcessingMetrics metrics,
    IEventJournal journal,
    IAgentHealthState health,
    IServiceProvider services,
    TimeProvider time) : IAgentStatusProvider
{
    public AgentStatus GetStatus(string state = "Running")
    {
        var all = devices.GetAll();
        var m = metrics.Snapshot();
        var xfs = ReadXfs();
        return new AgentStatus
        {
            AgentId = agent.EffectiveAgentId,
            Version = runtime.Version,
            ProcessId = runtime.ProcessId,
            State = state,
            StartedUtc = runtime.StartedUtc,
            UpdatedUtc = time.GetUtcNow(),
            Health = health.Last is null ? "Unknown" : health.Overall.ToString(),
            Devices = new DeviceSummary(
                all.Count,
                all.Count(d => d.Link == DeviceLinkState.Connecting),
                all.Count(d => d.Link == DeviceLinkState.Connected),
                all.Count(d => d.Link == DeviceLinkState.Recovering),
                all.Count(d => d.Link == DeviceLinkState.Unreachable),
                all.Count(d => d.Link == DeviceLinkState.Misconfigured),
                all.Count(d => d.IsStale)),
            Events = new EventEngineSummary(
                processor.IsRunning,
                processor.LastActivityUtc,
                m.QueueDepth,
                journal.LastSequence,
                m.Received,
                m.Published,
                m.DroppedNormal + m.DroppedCritical,
                m.JournalFailures,
                m.PoisonEvents,
                journal is not InMemoryEventJournal),
            Xfs = xfs,
            Diagnostics = BuildDiagnostics(state, all, xfs, health),
        };
    }

    /// <summary>
    /// Health is Unknown until the first health evaluation has finished. The heartbeat is written as soon as the process is up, so the first heartbeats
    /// normally say Unknown with the reason below; it must turn into Healthy, Degraded or Unhealthy within one HealthCheckInterval. If it stays
    /// Unknown the health monitor is not running, which is itself a fault.
    /// </summary>
    public static AgentDiagnostics BuildDiagnostics(string state, IReadOnlyList<DeviceStateEntry> all, XfsSummary? xfs, IAgentHealthState health)
    {
        var connected = all.Count(d => d.Link == DeviceLinkState.Connected && !d.IsStale);
        var failed = all.Where(d => d.Link is DeviceLinkState.Unreachable or DeviceLinkState.Misconfigured).Select(d => d.DeviceId).ToList();
        var pending = all.Count(d => d.Link is DeviceLinkState.Connecting or DeviceLinkState.Recovering);
        var lastRead = all.Count == 0 ? null : all.Max(d => d.LastSuccessUtc);
        var level =
            all.Count == 0 ? "NotConfigured"
            : xfs is not { Started: true } && connected == 0 && pending > 0 ? "Starting"
            : connected == all.Count && xfs is { Started: true } ? "Operational"
            : connected > 0 ? "Partial"
            : failed.Count == all.Count ? "Failed"
            : "Starting";
        return new AgentDiagnostics(
            state == "Running",
            xfs?.Started == true,
            all.Count,
            connected,
            pending,
            failed.Count,
            failed,
            lastRead,
            xfs?.RegisteredSessions ?? 0,
            xfs?.LastEventUtc,
            health.Last is null ? "Unknown" : health.Overall.ToString(),
            ExplainHealth(health.Last),
            level,
            all.Where(d => d.Link is DeviceLinkState.Unreachable or DeviceLinkState.Misconfigured).ToDictionary(d => d.DeviceId, d => d.LastError ?? "No reason was recorded."));
    }

    public static string ExplainHealth(Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport? report)
    {
        if (report is null)
        {
            return "The first health evaluation has not completed yet (expected for up to one HealthCheckInterval after start). Process liveness is proved; hardware monitoring is not yet.";
        }

        var problems = report.Entries.Where(e => e.Value.Status != Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy).Select(e => $"{e.Key}: {e.Value.Description}").ToList();
        return problems.Count == 0 ? "All health checks passed." : string.Join(" | ", problems);
    }

    private XfsSummary? ReadXfs()
    {
        try
        {
            var s = services.GetRequiredService<IXfsManager>().GetStatistics();
            return new XfsSummary(s.Started, s.OpenSessions, s.CallsFailed, s.WatchdogTrips, s.RegisteredSessions, s.Events.Received, s.Events.LastEventUtc);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            return null; // XFS is not available on this machine (non-Windows, or not registered); health reports it
        }
    }
}

/// <summary>Facts about this process that do not change.</summary>
public sealed class AgentRuntimeInfo(TimeProvider time)
{
    public string Version { get; } = typeof(AgentRuntimeInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public int ProcessId { get; } = Environment.ProcessId;

    public DateTimeOffset StartedUtc { get; } = time.GetUtcNow();
}
