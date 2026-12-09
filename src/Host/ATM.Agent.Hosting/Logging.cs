using Serilog;
using Serilog.Events;
using Microsoft.Extensions.Configuration;

namespace Atm360.Agent;

/// <summary>
/// Serilog setup. Defaults: a daily rolling file (14 days, 50 MB cap per file) under the data directory, and Windows Event Log entries for
/// warnings and above. The "Serilog" configuration section adjusts levels and may add sinks. The event log source must exist: the installer
/// creates it, because creating a source needs administrator rights that a service account should not have.
/// </summary>
public static class AgentLogging
{
    public const string EventLogSource = "ATM360 Agent";

    public static LoggerConfiguration Configure(LoggerConfiguration lc, IConfiguration configuration, AgentOptions agent, bool useEventLog)
    {
        lc.MinimumLevel.Information()
            .Enrich.FromLogContext()
            .Enrich.WithProperty("AgentId", agent.EffectiveAgentId)
            .WriteTo.File(
                Path.Combine(agent.LogDirectory, "agent-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 50L * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: false,
                flushToDiskInterval: TimeSpan.FromSeconds(1),
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {AgentId} {SourceContext}: {Message:lj}{NewLine}{Exception}");

        if (useEventLog && OperatingSystem.IsWindows())
        {
            lc.WriteTo.EventLog(AgentLogging.EventLogSource, logName: "Application", manageEventSource: false, restrictedToMinimumLevel: LogEventLevel.Warning);
        }

        return lc.ReadFrom.Configuration(configuration);
    }

    /// <summary>A minimal logger for failures that happen before the host exists (bad configuration, missing files).</summary>
    public static ILogger CreateBootstrap(AgentOptions agent, bool useEventLog)
    {
        var lc = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(agent.LogDirectory, "agent-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, shared: true);
        if (useEventLog && OperatingSystem.IsWindows())
        {
            lc.WriteTo.EventLog(EventLogSource, logName: "Application", manageEventSource: false, restrictedToMinimumLevel: LogEventLevel.Warning);
        }

        return lc.CreateLogger();
    }
}
