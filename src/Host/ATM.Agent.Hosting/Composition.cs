using Atm360.Devices.Vendors;
using Atm360.EventProcessing;
using Atm360.Agent.HostMonitor;
using Atm360.Agent.Transport;
using Atm360.Monitoring;
using Atm360.Xfs.Core;
using Atm360.Xfs.Platform;
using Atm360.Xfs.Platform.Configuration;
using Atm360.Xfs.Platform.Discovery;
using Atm360.Xfs.Native;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Atm360.Agent;

public static class AgentComposition
{
    public const string ServiceName = "ATM360Agent";

    /// <summary>
    /// Layers: appsettings.json next to the executable, then the machine's override file, then ATM360_ environment variables, then the command
    /// line. Later layers win. The override file keeps site settings out of the deployed package, so an upgrade never overwrites them.
    /// </summary>
    public static IConfigurationRoot BuildConfiguration(string[] args, string? baseDirectory = null, string? localOverridePath = null)
    {
        localOverridePath ??= ConfigFileFromArgs(args);
        var local = localOverridePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ATM360", "appsettings.Local.json");
        return new ConfigurationBuilder()
            .SetBasePath(baseDirectory ?? AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile(local, optional: true, reloadOnChange: false)
            .AddEnvironmentVariables("ATM360_")
            .AddCommandLine(args)
            .Build();
    }

    /// <summary>
    /// <c>--config-file=PATH</c> replaces %ProgramData%\ATM360\appsettings.Local.json as the site file. The installer uses it to check a site file with the
    /// agent's own validator before anything is installed; it changes nothing about how the service is configured.
    /// </summary>
    public static string? ConfigFileFromArgs(string[] args)
    {
        const string Prefix = "--config-file=";
        foreach (var a in args)
        {
            if (a.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                var path = a[Prefix.Length..].Trim('"');
                return path.Length == 0 ? null : Path.GetFullPath(path);
            }
        }

        return null;
    }

    public static AgentOptions BindAgent(IConfiguration configuration)
    {
        var a = new AgentOptions();
        configuration.GetSection(AgentOptions.SectionName).Bind(a);
        return a;
    }

    public static EventProcessingOptions BindEventProcessing(IConfiguration configuration, AgentOptions agent)
    {
        var o = new EventProcessingOptions();
        ApplyEventProcessing(o, configuration, agent);
        return o;
    }

    public static void ApplyEventProcessing(EventProcessingOptions o, IConfiguration configuration, AgentOptions agent)
    {
        o.AgentId = agent.EffectiveAgentId;
        var section = configuration.GetSection("EventProcessing");
        // a list given in configuration replaces the built-in default instead of being appended to it
        if (section.GetSection(nameof(EventProcessingOptions.FilterRules)).Exists())
        {
            o.FilterRules.Clear();
        }

        section.Bind(o);
        if (string.IsNullOrWhiteSpace(o.JournalDirectory))
        {
            o.JournalDirectory = agent.JournalDirectory;
        }
    }

    public static MonitoringOptions BindMonitoring(IConfiguration configuration)
    {
        var o = new MonitoringOptions();
        ApplyMonitoring(o, configuration);
        return o;
    }

    public static void ApplyMonitoring(MonitoringOptions o, IConfiguration configuration)
    {
        var section = configuration.GetSection("Monitoring");
        if (section.GetSection(nameof(MonitoringOptions.CriticalDeviceClasses)).Exists())
        {
            o.CriticalDeviceClasses.Clear();
        }

        section.Bind(o);
    }

    /// <summary>
    /// A device entry without <c>AtmId</c> belongs to this ATM. Without this its events carry the device id (CARD, CASH) in the ATM id field,
    /// which the server would read as several ATMs.
    /// </summary>
    internal static void DefaultAtmId(MonitoringOptions o, string agentId)
    {
        for (var i = 0; i < o.Devices.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(o.Devices[i].AtmId))
            {
                o.Devices[i] = o.Devices[i] with { AtmId = agentId };
            }
        }
    }

    /// <summary>
    /// Registers everything. Order is the start order of the hosted services, and the reverse of it is the stop order: lifecycle first (so it stops last),
    /// then the event engine, then device monitoring, then health and heartbeat. On shutdown monitoring therefore stops producing before the engine
    /// drains its queue and flushes the journal, and the Stopped marker is written after both.
    /// </summary>
    public static IServiceCollection AddAtm360Agent(this IServiceCollection services, IConfiguration configuration, Action<IServiceCollection>? preRegister = null)
    {
        var agent = BindAgent(configuration);
        services.AddSingleton(agent);
        services.TryAddTimeProvider();
        services.Configure<HostOptions>(o => o.ShutdownTimeout = agent.ShutdownTimeout);

        preRegister?.Invoke(services); // lets tests and special sites substitute the device factory, inventory and so on

        services.AddSingleton<AgentRuntimeInfo>();
        services.AddSingleton<HeartbeatFile>();
        services.AddSingleton<IFreeSpaceProvider, DriveFreeSpaceProvider>();

        // 1. lifecycle (starts first, stops last)
        services.AddSingleton<AgentLifecycleService>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AgentLifecycleService>());

        // 2. event engine, 3. monitoring
        // Shared XFS platform: the same discovery, profiles and version negotiation the XFS Explorer uses. The vendor profile decides the event
        // message numbers, the event window kind and the WFSOpen version attempts; nothing vendor specific is read from configuration.
        var platform = BindXfsPlatform(configuration);
        var discovery = new XfsEnvironmentDiscovery(platform, new PhysicalXfsFileProbe());
        services.TryAddSingleton<IXfsFileProbe, PhysicalXfsFileProbe>();
        if (OperatingSystem.IsWindows())
        {
            services.TryAddSingleton<Atm360.Xfs.Platform.Registry.IXfsRegistryReader, Atm360.Xfs.Platform.Registry.WindowsXfsRegistryReader>();
        }

        services.TryAddSingleton<IXfsEnvironmentDiscovery>(discovery);
        services.AddXfsPlatform(platform);
        var xfsEnvironment = discovery.Discover();
        var profile = xfsEnvironment.Profile;
        if (OperatingSystem.IsWindows() && Path.IsPathRooted(xfsEnvironment.DllPath ?? string.Empty))
        {
            // vendor DLLs beside msxfs.dll (for example C:\ProBase\bin) must be resolvable when it loads
            var dir = Path.GetDirectoryName(xfsEnvironment.DllPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            }
        }

        services.TryAddSingleton<IXfsMessagePump>(_ =>
            OperatingSystem.IsWindows()
                ? new ResilientMessagePump(CreateWin32Pump, requireTopLevel: profile.Capabilities.EventWindowTopLevel)
                : throw new PlatformNotSupportedException("The XFS message pump is only available on Windows."));
        // Event decoding: system events and an explicit Unknown payload are always on; the class decoders (IDC, CDM, PTR, PIN, SIU) carry ids that are not
        // yet verified against the specification and a capture, so they stay off until Xfs:Events:ClassDecoders is true (see docs/xfs-platform/EVENT-FRAMEWORK-COMPLETE.md).
        var decoders = new Atm360.Xfs.Events.XfsEventDecoderRegistry();
        Atm360.Xfs.Events.Decoding.StandardEventDecoders.RegisterSystemAndUnknown(decoders);
        if (bool.TryParse(configuration["Xfs:Events:ClassDecoders"], out var classDecoders) && classDecoders)
        {
            Atm360.Xfs.Events.Decoding.StandardEventDecoders.RegisterClassDecoders(decoders);
        }

        // CIM events (CWA 16926-15:2022 section 7): ids and payload layouts read from the specification, payload memory read only as far as it is confirmed readable.
        // On by default; Xfs:Events:CimDecoders=false turns it off and CIM events are then delivered with their raw ids only.
        if (!bool.TryParse(configuration["Xfs:Events:CimDecoders"], out var cimDecoders) || cimDecoders)
        {
            Atm360.Xfs.Cim.CimEventRegistration.RegisterCimEvents(decoders, Atm360.Xfs.Cim.NativeMemories.CreateDefault());
        }

        services.TryAddSingleton(decoders);
        services.AddAtm360Xfs(
            o =>
            {
                ApplyXfs(o, configuration);
                o.EventMessages = profile.EventMessages;
                o.ManagerVersionAttempts = profile.StartUpVersionAttempts;
            },
            n =>
            {
                n.LibraryPath = xfsEnvironment.DllPath is { } found && Path.IsPathRooted(found) ? found : null;
            });
        services.AddAtm360DeviceAdapters(o => ApplyCim(o, configuration));
        services.AddAtm360EventProcessing(o => ApplyEventProcessing(o, configuration, agent));
        services.AddAtm360Monitoring(o =>
        {
            ApplyMonitoring(o, configuration);
            DefaultAtmId(o, agent.EffectiveAgentId);
        });

        // 3b. transport to the server (off unless Transport:Enabled). Registered after the engine so it starts after it and stops before it.
        services.AddAtm360Transport(configuration, agent.EffectiveDataDirectory);

        // 3c. the computer inside the ATM (off unless HostMonitor:Enabled): conditions go into the event journal, snapshots go to the transport.
        services.AddAtm360HostMonitor(configuration, agent.EffectiveAgentId, xfsEnvironment.DllPath);

        // 3d. cash levels for the forecasts (Phase 14): offered to the transport, which sends them only when it is enabled.
        services.AddSingleton<Atm360.Agent.Transport.ICashLevelSource, CashLevelSource>();
        services.AddSingleton<Atm360.Agent.Transport.ICashAcceptorSource, CashAcceptorSource>();

        // 3e. remote operations (Phase 17, off unless RemoteOperations:Agent:Enabled): read-only diagnostics commands from the server, verified and run here.
        services.AddSingleton<Atm360.Diagnostics.ISnapshotSource, AgentSnapshotSource>();
        services.AddSingleton<Atm360.ServiceManagement.ISelfRestarter, HostSelfRestarter>();
        Atm360.RemoteOperations.Agent.AgentOperationsRegistration.AddAtm360AgentOperations(services, configuration, sp => sp.GetRequiredService<Atm360.Diagnostics.ISnapshotSource>());

        // 3f. self-healing (Phase 17E, off unless RemoteOperations:Agent:SelfHealing:Enabled): bounded, site-policy-limited, reported through the journal.
        services.AddSingleton<Atm360.SelfHealing.IHealingSignals, AgentHealingSignals>();
        services.AddSingleton<Atm360.SelfHealing.IHealingReporter>(sp => new JournalHealingReporter(agent.EffectiveAgentId,
            sp.GetRequiredService<AtmEventFactory>(), sp.GetRequiredService<IEventSubmitter>(), sp.GetRequiredService<ILogger<JournalHealingReporter>>()));
        Atm360.RemoteOperations.Agent.AgentOperationsRegistration.AddAtm360SelfHealing(services, configuration);

        // 3g. Vynamic View watcher (Phase 17H, off unless RemoteOperations:Agent:VynamicView:Enabled): service, process, loopback health and version, reported as conditions.
        services.AddSingleton<Atm360.AppManagement.IVynamicViewReporter>(sp => new JournalVynamicViewReporter(agent.EffectiveAgentId,
            sp.GetRequiredService<AtmEventFactory>(), sp.GetRequiredService<IEventSubmitter>(), sp.GetRequiredService<TimeProvider>()));
        Atm360.RemoteOperations.Agent.AgentOperationsRegistration.AddAtm360VynamicView(services, configuration);

        // 4. health and heartbeat
        services.AddSingleton<IAgentStatusProvider, AgentStatusProvider>();
        services.AddSingleton<AgentHealthMonitor>();
        services.AddSingleton<IAgentHealthState>(sp => sp.GetRequiredService<AgentHealthMonitor>());
        services.AddHealthChecks()
            .AddCheck<EventEngineHealthCheck>("event-engine", tags: ["agent"])
            .AddCheck<DevicesHealthCheck>("devices", tags: ["agent"])
            .AddCheck<XfsHealthCheck>("xfs", tags: ["agent"])
            .AddCheck<JournalStorageHealthCheck>("journal-storage", tags: ["agent"]);
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AgentHealthMonitor>());
        services.AddSingleton<AgentHeartbeatService>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AgentHeartbeatService>());
        return services;
    }

    // CA1416 does not follow OperatingSystem.IsWindows() into a lambda or method group; the only caller is already inside that guard.
#pragma warning disable CA1416
    private static IXfsMessagePump CreateWin32Pump(bool messageOnly) => new Win32MessagePump(messageOnly);
#pragma warning restore CA1416

    private static void TryAddTimeProvider(this IServiceCollection services) =>
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System);

    /// <summary>
    /// Only plain settings are bound. EnableExecute and the execute policy are deliberately not configurable: this agent monitors, and a setting
    /// in a text file must not be able to make it command hardware (Phase 4 decision).
    /// </summary>
    /// <summary>
    /// CIM cash-unit reading. Xfs:Cim:ReadCashUnits (default true) turns the read-only category 1303 read on or off; Xfs:Cim:ConfirmedUnits lists the logical units an
    /// operator confirmed against the DN diagnostics (logical number, plus physical id, currency and denomination where known). Only a matching entry makes a unit
    /// "Verified"; the Agent never verifies a unit itself.
    /// </summary>
    internal static void ApplyCim(Atm360.Devices.Vendors.VendorAdapterOptions o, IConfiguration configuration)
    {
        var s = configuration.GetSection("Xfs:Cim");
        if (bool.TryParse(s["ReadCashUnits"], out var read))
        {
            o.Policy.Cim.ReadCashUnits = read;
        }

        if (bool.TryParse(s["ReadNoteTypes"], out var types))
        {
            o.Policy.Cim.ReadNoteTypes = types;
        }

        foreach (var c in s.GetSection("ConfirmedUnits").GetChildren())
        {
            if (!int.TryParse(c["LogicalNumber"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var logical))
            {
                continue;
            }

            o.Policy.Cim.ConfirmedUnits.Add(new Atm360.Devices.Xfs.CimConfirmedUnit
            {
                LogicalNumber = logical,
                PhysicalUnitId = string.IsNullOrWhiteSpace(c["PhysicalUnitId"]) ? null : c["PhysicalUnitId"],
                Currency = string.IsNullOrWhiteSpace(c["Currency"]) ? null : c["Currency"],
                Denomination = long.TryParse(c["Denomination"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null,
                ConfirmedBy = c["ConfirmedBy"],
                Evidence = c["Evidence"],
            });
        }
    }

    private static void ApplyXfs(Atm360.Xfs.Core.XfsOptions o, IConfiguration configuration)
    {
        var s = configuration.GetSection("Xfs");
        if (!string.IsNullOrWhiteSpace(s["AppId"]))
        {
            o.AppId = s["AppId"]!;
        }

        o.DefaultCallTimeout = s.GetValue("DefaultCallTimeout", o.DefaultCallTimeout);
        o.WatchdogGrace = s.GetValue("WatchdogGrace", o.WatchdogGrace);
        o.CancelGrace = s.GetValue("CancelGrace", o.CancelGrace);
        o.CloseTimeout = s.GetValue("CloseTimeout", o.CloseTimeout);
        o.TraceLevel = s.GetValue("TraceLevel", o.TraceLevel);
    }

    /// <summary>
    /// Binds the <c>Xfs</c> section into the shared platform options. A list in configuration replaces the default list (the binder would append).
    /// <c>Xfs:LibraryPath</c> is the old name of <c>Xfs:DllPath</c> and is still read.
    /// </summary>
    internal static XfsPlatformOptions BindXfsPlatform(IConfiguration configuration)
    {
        var section = configuration.GetSection("Xfs");
        var o = new XfsPlatformOptions();
        foreach (var name in new[] { nameof(XfsPlatformOptions.AdditionalDllPaths), nameof(XfsPlatformOptions.RegistrySearchRoots) })
        {
            if (section.GetSection(name).Exists())
            {
                if (name == nameof(XfsPlatformOptions.AdditionalDllPaths))
                {
                    o.AdditionalDllPaths.Clear();
                }
                else
                {
                    o.RegistrySearchRoots.Clear();
                }
            }
        }

        section.Bind(o, b => b.ErrorOnUnknownConfiguration = false);
        if (string.IsNullOrWhiteSpace(o.DllPath) && !string.IsNullOrWhiteSpace(section["LibraryPath"]))
        {
            o.DllPath = section["LibraryPath"];
        }

        return o;
    }

    /// <summary>Builds the host. The caller runs it.</summary>
    public static IHost Build(string[] args, Action<IServiceCollection>? preRegister = null, IConfiguration? configuration = null, bool useEventLog = true, bool useSerilog = true)
    {
        configuration ??= BuildConfiguration(args);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true });
        builder.Configuration.AddConfiguration(configuration);
        builder.Services.AddWindowsService(o => o.ServiceName = ServiceName);
        builder.Services.AddLogging();
        var agent = BindAgent(configuration);
        if (useSerilog)
        {
            builder.Services.AddSerilog(lc => AgentLogging.Configure(lc, configuration, agent, useEventLog), writeToProviders: false);
        }

        if (Environment.UserInteractive && !Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
        {
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        }

        builder.Services.AddAtm360Agent(configuration, preRegister);
        return builder.Build();
    }
}
