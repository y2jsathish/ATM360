using System.Text.Json;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.Agent;

/// <summary>Reads and writes the heartbeat file. The write is atomic (temporary file, then replace), so a reader never sees half a file.</summary>
public sealed class HeartbeatFile(AgentOptions agent)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Path => agent.HeartbeatFilePath;

    public void Write(AgentStatus status)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(status, Json));
        File.Move(tmp, Path, overwrite: true);
    }

    public (string State, DateTimeOffset UpdatedUtc)? ReadPrevious()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(Path));
            var state = doc.RootElement.GetProperty("State").GetString() ?? string.Empty;
            var updated = doc.RootElement.GetProperty("UpdatedUtc").GetDateTimeOffset();
            return (state, updated);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// Start and stop bookkeeping. Registered first, so it starts before the engine (its events wait in the queue until the processor runs) and stops
/// last, after the engine has drained and flushed. At start it reads the previous heartbeat file: a state of Running means the last run ended
/// without a clean stop (crash, kill, power cut) and an event says so. At the beginning of shutdown it announces AgentStopping, and at the very end
/// it writes the Stopped state.
/// </summary>
public sealed class AgentLifecycleService(
    AgentOptions agent,
    HeartbeatFile file,
    IAgentStatusProvider status,
    AgentRuntimeInfo runtime,
    AtmEventFactory factory,
    IEventSubmitter submitter,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<AgentLifecycleService>? logger = null,
    Atm360.Xfs.Platform.Discovery.IXfsEnvironmentDiscovery? xfsDiscovery = null,
    Microsoft.Extensions.Options.IOptions<Atm360.Monitoring.MonitoringOptions>? monitoring = null,
    Atm360.Xfs.Platform.Registry.IXfsRegistryReader? xfsRegistry = null,
    Atm360.Xfs.Platform.Discovery.IXfsFileProbe? files = null,
    Atm360.Xfs.Platform.Configuration.XfsPlatformOptions? xfsOptions = null) : IHostedService
{
    private CancellationTokenRegistration _stopping;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var previous = file.ReadPrevious();
        if (previous is { State: "Running" })
        {
            logger?.LogWarning("The previous run did not stop cleanly. Its last heartbeat was {Heartbeat:u}.", previous.Value.UpdatedUtc);
            Submit(EventTypes.UncleanShutdownDetected, SeverityLevel.Warning, new KeyValuePair<string, string>("previous_heartbeat_utc", previous.Value.UpdatedUtc.ToString("u", System.Globalization.CultureInfo.InvariantCulture)));
        }

        Submit(EventTypes.AgentStarted, SeverityLevel.Info, new KeyValuePair<string, string>("version", runtime.Version), new KeyValuePair<string, string>("pid", runtime.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        TryWrite("Running");
        _stopping = lifetime.ApplicationStopping.Register(() => Submit(EventTypes.AgentStopping, SeverityLevel.Info, new KeyValuePair<string, string>("version", runtime.Version)));
        if (xfsDiscovery is not null && logger is not null)
        {
            var env = xfsDiscovery.Discover();
            logger.LogInformation("XFS environment: manager DLL {Dll} (version {DllVersion}), vendor profile {Profile} ({Evidence}), field verified {Verified}.",
                env.DllPath ?? "(not found)", env.DllFileVersion ?? "unknown", env.Profile.Id, env.ProfileEvidence, env.Profile.FieldVerified);
            foreach (var warning in env.Warnings)
            {
                logger.LogWarning("XFS environment: {Warning}", warning);
            }

            if (monitoring is not null && xfsRegistry is not null && files is not null)
            {
                var known = new Atm360.Xfs.Platform.Registry.XfsRegistryCatalog(xfsRegistry, files, xfsOptions?.RegistrySearchRoots).LogicalServiceNames();
                foreach (var message in XfsLogicalNameAudit.Check([.. monitoring.Value.Devices.Select(d => d.LogicalName)], known))
                {
                    logger.LogWarning("XFS environment: {Warning}", message);
                }
            }
        }

        logger?.LogInformation("ATM360 agent {AgentId} version {Version} started (process {Pid}).", agent.EffectiveAgentId, runtime.Version, runtime.ProcessId);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Dispose();
        TryWrite("Stopped");
        logger?.LogInformation("ATM360 agent {AgentId} stopped cleanly.", agent.EffectiveAgentId);
        return Task.CompletedTask;
    }

    private void Submit(string type, SeverityLevel severity, params KeyValuePair<string, string>[] attributes) =>
        submitter.Submit(factory.Create(agent.EffectiveAgentId, EventClass.Agent, type, severity, time.GetUtcNow(), attributes: attributes));

    private void TryWrite(string state)
    {
        try
        {
            file.Write(status.GetStatus(state));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogError(ex, "Could not write the heartbeat file {Path}.", file.Path);
        }
    }
}

/// <summary>Refreshes the heartbeat file every interval and writes a heartbeat event less often.</summary>
public sealed class AgentHeartbeatService(
    AgentOptions agent,
    HeartbeatFile file,
    IAgentStatusProvider status,
    AtmEventFactory factory,
    IEventSubmitter submitter,
    TimeProvider time,
    ILogger<AgentHeartbeatService>? logger = null) : BackgroundService
{
    private DateTimeOffset _lastEvent = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(agent.HeartbeatInterval, time);
        do
        {
            Beat();
        }
        while (await NextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    public void Beat()
    {
        try
        {
            var s = status.GetStatus();
            file.Write(s);
            var now = time.GetUtcNow();
            if (now - _lastEvent >= agent.HeartbeatEventInterval)
            {
                _lastEvent = now;
                submitter.Submit(factory.Create(
                    agent.EffectiveAgentId,
                    EventClass.Agent,
                    EventTypes.AgentHeartbeat,
                    SeverityLevel.Info,
                    now,
                    attributes:
                    [
                        new("status", s.Health),
                        new("uptime_seconds", ((long)s.UptimeSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        new("version", s.Version),
                    ]));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogError(ex, "Could not write the heartbeat file {Path}.", file.Path);
        }
    }

    private static async Task<bool> NextAsync(PeriodicTimer timer, CancellationToken ct)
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

/// <summary>Compares the configured XFS logical names with the ones in the XFS registry, so a typo or a missing service shows in the log at start-up.</summary>
public static class XfsLogicalNameAudit
{
    public static IReadOnlyList<string> Check(IReadOnlyList<string> configured, IReadOnlyList<string> inRegistry)
    {
        if (configured.Count == 0)
        {
            return [];
        }

        if (inRegistry.Count == 0)
        {
            return ["no XFS logical services were found in the registry; the configured devices cannot be checked."];
        }

        return
        [
            .. configured
                .Where(n => !string.IsNullOrWhiteSpace(n) && !inRegistry.Contains(n, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(n => $"configured logical service '{n}' is not in the XFS registry (found: {string.Join(", ", inRegistry)})."),
        ];
    }
}
