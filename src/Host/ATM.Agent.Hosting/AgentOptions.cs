namespace Atm360.Agent;

/// <summary>Settings of the agent process itself (configuration section "Agent"). Empty strings mean "use the default".</summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Identifies this agent in events about the agent itself. Defaults to the machine name.</summary>
    public string AgentId { get; set; } = string.Empty;

    /// <summary>Root of logs, journal and the heartbeat file. Defaults to <c>%ProgramData%\ATM360</c>.</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>How often the status snapshot and the heartbeat file are refreshed.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a heartbeat event is written to the event stream. Longer than the file interval to keep the journal small.</summary>
    public TimeSpan HeartbeatEventInterval { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The event processor is reported stalled when its loop has been silent for this long (it normally ticks every second).</summary>
    public TimeSpan ProcessorStallAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>After start, a component that is not up yet is reported as starting (Degraded) rather than failed, for this long.</summary>
    public TimeSpan StartupGrace { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Fraction of queue capacity above which the event queue is reported degraded.</summary>
    public double QueueDegradedFraction { get; set; } = 0.8;

    /// <summary>Free space on the journal volume below which health is Degraded.</summary>
    public long DiskLowBytes { get; set; } = 500L * 1024 * 1024;

    /// <summary>Free space on the journal volume below which health is Unhealthy.</summary>
    public long DiskCriticalBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>How long the host waits for services to stop before giving up. The event engine uses part of it to drain its queue.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public string EffectiveAgentId => string.IsNullOrWhiteSpace(AgentId) ? Environment.MachineName : AgentId.Trim();

    public string EffectiveDataDirectory => string.IsNullOrWhiteSpace(DataDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ATM360")
        : DataDirectory.Trim();

    public string HeartbeatFilePath => Path.Combine(EffectiveDataDirectory, "heartbeat.json");

    public string LogDirectory => Path.Combine(EffectiveDataDirectory, "logs");

    public string JournalDirectory => Path.Combine(EffectiveDataDirectory, "journal");
}

/// <summary>Process exit codes. The service control manager restarts on any non-zero code, so these exist for diagnosis and for scripts.</summary>
public static class AgentExitCodes
{
    public const int Success = 0;
    public const int RuntimeFailure = 1;
    public const int Usage = 64;
    public const int Configuration = 78;
}

public enum AgentCommand
{
    Run,
    ValidateConfig,
    Version,
    Help,
    DiscoverDevices,
}

/// <summary>The few command-line switches the agent understands. Everything else is passed to the configuration system (<c>--Section:Key=value</c>).</summary>
public static class AgentCommandLine
{
    public static AgentCommand Parse(string[] args, out string? error)
    {
        error = null;
        var command = AgentCommand.Run;
        foreach (var a in args)
        {
            switch (a.ToLowerInvariant())
            {
                case "--validate-config":
                    command = AgentCommand.ValidateConfig;
                    break;
                case "--discover-devices":
                    command = AgentCommand.DiscoverDevices;
                    break;
                case "--version":
                    command = AgentCommand.Version;
                    break;
                case "--help" or "-h" or "-?" or "/?":
                    command = AgentCommand.Help;
                    break;
                case "--console":
                    break; // accepted for clarity: running outside the service control manager is automatic
                default:
                    if (!a.StartsWith("--", StringComparison.Ordinal) || !a.Contains('=', StringComparison.Ordinal))
                    {
                        error = $"Unknown argument '{a}'. Settings are given as --Section:Key=value.";
                        return AgentCommand.Help;
                    }

                    break;
            }
        }

        return command;
    }

    public const string HelpText = """
        ATM360 Agent

          ATM360.Agent.exe                     Run (as a Windows Service under the service control manager, otherwise in the console)
          ATM360.Agent.exe --console           Same, explicit
          ATM360.Agent.exe --validate-config   Check configuration and exit (0 = valid, 78 = invalid)
          ATM360.Agent.exe --discover-devices Print the XFS logical services found on this machine and a Monitoring:Devices snippet (read-only, changes nothing)
          ATM360.Agent.exe --version
          ATM360.Agent.exe --config-file=PATH  Use PATH as the site file instead of %ProgramData%\ATM360\appsettings.Local.json (with --validate-config: check a file before installing it)
          ATM360.Agent.exe --Section:Key=value Override a setting, for example --Agent:AgentId=ATM0042

        Configuration: appsettings.json, then %ProgramData%\ATM360\appsettings.Local.json, then ATM360_ environment variables, then the command line.
        """;
}
