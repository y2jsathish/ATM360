using Atm360.Agent.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.HostMonitor;

public static class HostMonitorServiceCollectionExtensions
{
    /// <summary>
    /// Registers the host monitor when <c>HostMonitor:Enabled</c> is true. Returns whether it did. <paramref name="discoveredXfsManagerPath"/> is where
    /// the shared XFS discovery found msxfs.dll; it is used when <c>HostMonitor:XfsManagerPath</c> is not set, so the probe looks where the Agent loads from.
    /// </summary>
    public static bool AddAtm360HostMonitor(this IServiceCollection services, IConfiguration configuration, string atmId, string? discoveredXfsManagerPath = null)
    {
        var o = new HostMonitorOptions();
        configuration.GetSection(HostMonitorOptions.SectionName).Bind(o);
        if (string.IsNullOrWhiteSpace(o.XfsManagerPath) && !string.IsNullOrWhiteSpace(discoveredXfsManagerPath))
        {
            o.XfsManagerPath = discoveredXfsManagerPath;
        }

        if (!o.Enabled)
        {
            return false;
        }

        var errors = o.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("HostMonitor configuration is invalid: " + string.Join(" ", errors));
        }

        services.AddSingleton(Options.Create(o));
        services.AddSingleton(o);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IHostEnvironment, SystemEnvironment>();
        services.AddSingleton<IHostProbe>(sp => new CpuProbe(sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<IHostProbe>(sp => new MemoryProbe(sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<IHostProbe>(sp => new DiskProbe(sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<IHostProbe>(sp => new NetworkProbe(sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<IHostProbe>(sp => new ServiceProbe(sp.GetRequiredService<IHostEnvironment>(), o));
        services.AddSingleton<IHostProbe>(sp => new ApplicationProbe(sp.GetRequiredService<IHostEnvironment>(), o));
        services.AddSingleton<IHostProbe>(sp => new XfsManagerProbe(sp.GetRequiredService<IHostEnvironment>(), o));
        services.AddSingleton<IHostProbe>(sp => new OsProbe(sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<IHostProbe>(sp => new BiosProbe(sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<IHostProbe>(sp => new AmtProbe(sp.GetRequiredService<IHostEnvironment>(), o));
        services.AddSingleton<HostMonitorStatus>();
        services.AddSingleton(sp => new HostSnapshotCollector(sp.GetServices<IHostProbe>(), o, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HostSnapshotCollector>>()));
        services.AddSingleton(sp => new HostMonitorService(atmId, sp.GetRequiredService<HostSnapshotCollector>(), sp.GetRequiredService<IOptions<HostMonitorOptions>>(),
            sp.GetRequiredService<Atm360.EventProcessing.AtmEventFactory>(), sp.GetRequiredService<Atm360.EventProcessing.IEventSubmitter>(),
            sp.GetRequiredService<HostMonitorStatus>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HostMonitorService>>()));
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<HostMonitorService>());
        services.AddSingleton<IHostSnapshotSource>(sp => sp.GetRequiredService<HostMonitorService>());
        services.AddHealthChecks().AddCheck<HostMonitorHealthCheck>("host-monitor", tags: ["agent"]);
        services.AddSingleton<HostMonitorHealthCheck>();
        return true;
    }
}

/// <summary>Degraded (never unhealthy: a host report is not worth restarting the agent for) when sampling has stopped or a probe keeps failing.</summary>
public sealed class HostMonitorHealthCheck(HostMonitorStatus status, IOptions<HostMonitorOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var (last, error, active, unavailable) = status.Snapshot();
        var data = new Dictionary<string, object> { ["activeConditions"] = string.Join(",", active), ["unavailableSections"] = unavailable };
        if (error is not null)
        {
            return Task.FromResult(HealthCheckResult.Degraded("Sampling the host failed: " + error, data: data));
        }

        if (last is null)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Waiting for the first sample.", data));
        }

        return Task.FromResult(time.GetUtcNow() - last > options.Value.SampleInterval * 5
            ? HealthCheckResult.Degraded($"No sample since {last:u}.", data: data)
            : HealthCheckResult.Healthy(active.Count == 0 ? "No host conditions." : $"{active.Count} host conditions raised.", data));
    }
}
