using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.Configuration;

namespace Atm360.Agent;

/// <summary>
/// Checks the configuration before anything starts, and reports every problem at once. A service that fails to start with one cryptic line in the
/// event log costs a site visit; a full list costs a phone call. The same checks run for <c>--validate-config</c> (used by the installer) and at start-up.
/// </summary>
public static class ConfigurationValidator
{
    public static IReadOnlyList<string> Validate(IConfiguration configuration)
    {
        var errors = new List<string>();
        var agent = Bind<AgentOptions>(configuration, AgentOptions.SectionName, errors) ?? new AgentOptions();
        ValidateAgent(agent, errors);
        var monitoring = BindMonitoring(configuration, errors);
        ValidateMonitoring(monitoring, configuration, agent.EffectiveAgentId, errors);
        var events = AgentComposition.BindEventProcessing(configuration, agent);
        ValidateEvents(events, agent, errors);
        CheckListsBound(configuration, events, errors);
        var transport = Bind<Atm360.Agent.Transport.TransportOptions>(configuration, Atm360.Agent.Transport.TransportOptions.SectionName, errors);
        if (transport is not null)
        {
            errors.AddRange(transport.Validate());
        }

        try
        {
            errors.AddRange(Atm360.Xfs.Platform.Configuration.XfsPlatformOptionsValidator.Validate(AgentComposition.BindXfsPlatform(configuration)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            errors.Add($"Xfs: {ex.GetBaseException().Message}");
        }

        var host = Bind<Atm360.Agent.HostMonitor.HostMonitorOptions>(configuration, Atm360.Agent.HostMonitor.HostMonitorOptions.SectionName, errors);
        if (host is { Enabled: true })
        {
            errors.AddRange(host.Validate());
        }

        return errors;
    }

    private static T? Bind<T>(IConfiguration configuration, string section, List<string> errors)
        where T : class, new()
    {
        try
        {
            var o = new T();
            configuration.GetSection(section).Bind(o, b => b.ErrorOnUnknownConfiguration = false);
            return o;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            errors.Add($"{section}: {ex.GetBaseException().Message}");
            return null;
        }
    }

    private static MonitoringOptions? BindMonitoring(IConfiguration configuration, List<string> errors)
    {
        try
        {
            return AgentComposition.BindMonitoring(configuration);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            errors.Add($"Monitoring: {ex.GetBaseException().Message}");
            return null;
        }
    }

    private static void ValidateAgent(AgentOptions a, List<string> errors)
    {
        Positive(a.HeartbeatInterval, "Agent:HeartbeatInterval", errors);
        Positive(a.HeartbeatEventInterval, "Agent:HeartbeatEventInterval", errors);
        Positive(a.HealthCheckInterval, "Agent:HealthCheckInterval", errors);
        Positive(a.ProcessorStallAfter, "Agent:ProcessorStallAfter", errors);
        Positive(a.ShutdownTimeout, "Agent:ShutdownTimeout", errors);
        if (a.QueueDegradedFraction is <= 0 or > 1)
        {
            errors.Add("Agent:QueueDegradedFraction must be greater than 0 and at most 1.");
        }

        if (a.DiskCriticalBytes > a.DiskLowBytes)
        {
            errors.Add("Agent:DiskCriticalBytes must not exceed Agent:DiskLowBytes.");
        }

        if (a.EffectiveAgentId.Length > 64)
        {
            errors.Add("Agent:AgentId must be at most 64 characters.");
        }

        CheckWritable(a.EffectiveDataDirectory, "Agent:DataDirectory", errors);
    }

    private static void ValidateMonitoring(MonitoringOptions? m, IConfiguration configuration, string agentId, List<string> errors)
    {
        if (m is null)
        {
            return;
        }

        // The configuration binder silently drops a list entry it cannot convert (a mistyped DeviceClass, say), which would leave a device
        // unmonitored with no error. So the raw entries are validated here, and the count is compared with what was actually bound.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var raw = configuration.GetSection("Monitoring:Devices").GetChildren().ToList();
        for (var i = 0; i < raw.Count; i++)
        {
            var d = raw[i];
            var where = $"Monitoring:Devices:{d.Key}";
            var id = d["DeviceId"];
            if (string.IsNullOrWhiteSpace(id))
            {
                errors.Add($"{where}: DeviceId is required.");
            }
            else if (!seen.Add(id))
            {
                errors.Add($"{where}: DeviceId '{id}' is used more than once.");
            }

            // One agent monitors one ATM: a device whose AtmId names another ATM would put its events under the wrong terminal.
            var atmId = d["AtmId"];
            if (!string.IsNullOrWhiteSpace(atmId) && !string.Equals(atmId.Trim(), agentId, StringComparison.Ordinal))
            {
                errors.Add($"{where}: AtmId '{atmId}' differs from Agent:AgentId '{agentId}'. One agent monitors one ATM; leave AtmId out to use the AgentId.");
            }

            if (string.IsNullOrWhiteSpace(d["LogicalName"]))
            {
                errors.Add($"{where}: LogicalName (the XFS logical service name) is required.");
            }

            if (!Enum.TryParse<DeviceClass>(d["DeviceClass"], true, out var cls) || !Enum.IsDefined(cls))
            {
                errors.Add($"{where}: DeviceClass '{d["DeviceClass"]}' is not one of {string.Join(", ", Enum.GetNames<DeviceClass>())}.");
            }

            if (!string.IsNullOrWhiteSpace(d["Vendor"]) && (!Enum.TryParse<VendorType>(d["Vendor"], true, out var vendor) || !Enum.IsDefined(vendor)))
            {
                errors.Add($"{where}: Vendor '{d["Vendor"]}' is not one of {string.Join(", ", Enum.GetNames<VendorType>())}.");
            }
        }

        if (m.Devices.Count != raw.Count && errors.Count == 0)
        {
            errors.Add($"Monitoring:Devices: {raw.Count} entries are configured but only {m.Devices.Count} could be read.");
        }

        Positive(m.DefaultPollInterval, "Monitoring:DefaultPollInterval", errors);
        foreach (var (cls, interval) in m.PollIntervals)
        {
            Positive(interval, $"Monitoring:PollIntervals:{cls}", errors);
        }

        Positive(m.FailureRetryInterval, "Monitoring:FailureRetryInterval", errors);
        Positive(m.RecoveryInitialBackoff, "Monitoring:RecoveryInitialBackoff", errors);
        if (m.RecoveryMaxBackoff < m.RecoveryInitialBackoff)
        {
            errors.Add("Monitoring:RecoveryMaxBackoff must be at least RecoveryInitialBackoff.");
        }

        if (m.FailuresBeforeRecovery < 1)
        {
            errors.Add("Monitoring:FailuresBeforeRecovery must be at least 1.");
        }

        if (m.PollJitter is < 0 or >= 1)
        {
            errors.Add("Monitoring:PollJitter must be at least 0 and below 1.");
        }
    }

    private static void CheckListsBound(IConfiguration configuration, EventProcessingOptions e, List<string> errors)
    {
        var rules = configuration.GetSection("EventProcessing:FilterRules").GetChildren().Count();
        if (rules > 0 && e.FilterRules.Count != rules)
        {
            errors.Add($"EventProcessing:FilterRules: {rules} rules are configured but only {e.FilterRules.Count} could be read (check Action, EventClass, DeviceClass and severity names).");
        }

        var catalog = configuration.GetSection("EventProcessing:Catalog").GetChildren().Count();
        if (catalog > 0 && e.Catalog.Count != catalog)
        {
            errors.Add($"EventProcessing:Catalog: {catalog} entries are configured but only {e.Catalog.Count} could be read (EventClass, RawEventId and EventType are required).");
        }
    }

    private static void ValidateEvents(EventProcessingOptions e, AgentOptions a, List<string> errors)
    {
        if (e.NormalQueueCapacity < 1 || e.CriticalQueueCapacity < 1)
        {
            errors.Add("EventProcessing: queue capacities must be at least 1.");
        }

        Positive(e.DedupWindow, "EventProcessing:DedupWindow", errors);
        Positive(e.IdleTick, "EventProcessing:IdleTick", errors);
        Positive(e.JournalRetention, "EventProcessing:JournalRetention", errors);
        if (e.JournalSegmentBytes < 4096)
        {
            errors.Add("EventProcessing:JournalSegmentBytes must be at least 4096.");
        }

        if (e.JournalMaxTotalBytes < e.JournalSegmentBytes * 2)
        {
            errors.Add("EventProcessing:JournalMaxTotalBytes must hold at least two segments.");
        }

        if (e.MaxBatch < 1 || e.ReplayPageSize < 1)
        {
            errors.Add("EventProcessing: MaxBatch and ReplayPageSize must be at least 1.");
        }

        if (!string.IsNullOrWhiteSpace(e.JournalDirectory))
        {
            CheckWritable(e.JournalDirectory, "EventProcessing:JournalDirectory", errors);
        }
        else
        {
            CheckWritable(a.JournalDirectory, "Agent:DataDirectory (journal)", errors);
        }
    }

    private static void Positive(TimeSpan value, string name, List<string> errors)
    {
        if (value <= TimeSpan.Zero)
        {
            errors.Add($"{name} must be greater than zero.");
        }
    }

    private static void CheckWritable(string directory, string name, List<string> errors)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            errors.Add($"{name}: '{directory}' is not writable ({ex.Message}).");
        }
    }
}
