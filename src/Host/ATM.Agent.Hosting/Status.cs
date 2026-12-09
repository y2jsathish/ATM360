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

public sealed record XfsSummary(bool Started, int OpenSessions, long CallsFailed, long WatchdogTrips);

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
            Xfs = ReadXfs(),
        };
    }

    private XfsSummary? ReadXfs()
    {
        try
        {
            var s = services.GetRequiredService<IXfsManager>().GetStatistics();
            return new XfsSummary(s.Started, s.OpenSessions, s.CallsFailed, s.WatchdogTrips);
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
