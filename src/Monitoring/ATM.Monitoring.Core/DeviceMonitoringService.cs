using Atm360.Devices;
using Atm360.Devices.Vendors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Monitoring;

public interface IDeviceInventory
{
    Task<IReadOnlyList<DeviceDescriptor>> GetDevicesAsync(CancellationToken cancellationToken);
}

/// <summary>Default inventory: the devices listed in <see cref="MonitoringOptions.Devices"/>. Later phases replace it with the database.</summary>
public sealed class OptionsDeviceInventory(IOptions<MonitoringOptions> options) : IDeviceInventory
{
    public Task<IReadOnlyList<DeviceDescriptor>> GetDevicesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DeviceDescriptor>>([.. options.Value.Devices]);
}

public interface IDeviceMonitoringService
{
    Task AddDeviceAsync(DeviceDescriptor descriptor, CancellationToken cancellationToken = default);

    Task<bool> RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>Asks for an early read of the device (for example after an operator action). Returns false for an unknown device.</summary>
    bool RequestRefresh(string deviceId);

    IDeviceStateReader States { get; }

    IAtmStateReader Atms { get; }
}

/// <summary>
/// The device monitoring service: starts one supervisor per device from the inventory, accepts devices at run time, and stops
/// everything cleanly. Hosted as a BackgroundService so the Phase 8 Windows Service host only needs to register it.
/// </summary>
public sealed class DeviceMonitoringService : BackgroundService, IDeviceMonitoringService
{
    private readonly IDeviceFactory _factory;
    private readonly DeviceStateCache _cache;
    private readonly AtmStateTracker _atms;
    private readonly IDeviceInventory _inventory;
    private readonly MonitoringOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceMonitoringService> _logger;
    private readonly IReadOnlyList<IDeviceNotificationSink> _sinks;
    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceSupervisor> _supervisors = new(StringComparer.Ordinal);
    private bool _stopping;

    public DeviceMonitoringService(
        IDeviceFactory factory,
        DeviceStateCache cache,
        AtmStateTracker atms,
        IDeviceInventory inventory,
        IOptions<MonitoringOptions> options,
        TimeProvider? time = null,
        ILogger<DeviceMonitoringService>? logger = null,
        IEnumerable<IDeviceNotificationSink>? sinks = null)
    {
        _sinks = [.. sinks ?? []];
        _factory = factory;
        _cache = cache;
        _atms = atms;
        _inventory = inventory;
        _options = options.Value;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<DeviceMonitoringService>.Instance;
    }

    public IDeviceStateReader States => _cache;

    public IAtmStateReader Atms => _atms;

    public Task AddDeviceAsync(DeviceDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_gate)
        {
            if (_stopping)
            {
                throw new InvalidOperationException("The monitoring service is stopping.");
            }

            if (_supervisors.ContainsKey(descriptor.DeviceId))
            {
                throw new InvalidOperationException($"Device '{descriptor.DeviceId}' is already monitored.");
            }

            _cache.Register(descriptor);
            var supervisor = new DeviceSupervisor(descriptor, _factory, _cache, _options, _time, _logger, null, _sinks);
            _supervisors[descriptor.DeviceId] = supervisor;
            supervisor.Start();
        }

        return Task.CompletedTask;
    }

    public async Task<bool> RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        DeviceSupervisor? supervisor;
        lock (_gate)
        {
            if (!_supervisors.Remove(deviceId, out supervisor))
            {
                return false;
            }
        }

        await supervisor.DisposeAsync().ConfigureAwait(false);
        _cache.Remove(deviceId);
        return true;
    }

    public bool RequestRefresh(string deviceId)
    {
        lock (_gate)
        {
            if (!_supervisors.TryGetValue(deviceId, out var supervisor))
            {
                return false;
            }

            supervisor.RequestRefresh();
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var descriptor in await _inventory.GetDevicesAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await AddDeviceAsync(descriptor, stoppingToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogError(ex, "Skipping device {DeviceId} from the inventory.", descriptor.DeviceId);
                }
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        finally
        {
            await StopAllAsync().ConfigureAwait(false);
        }
    }

    private async Task StopAllAsync()
    {
        List<DeviceSupervisor> all;
        lock (_gate)
        {
            _stopping = true;
            all = [.. _supervisors.Values];
            _supervisors.Clear();
        }

        await Task.WhenAll(all.Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(false);
    }
}

/// <summary>Marks stale statuses and re-evaluates ATM state on a timer (stale data and maintenance windows are changes with no event).</summary>
public sealed class StalenessWorker(DeviceStateCache cache, AtmStateTracker atms, IOptions<MonitoringOptions> options, TimeProvider? time = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.StalenessSweepInterval;
        var clock = time ?? TimeProvider.System;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(interval, clock, stoppingToken).ConfigureAwait(false);
                Sweep();
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }

    internal void Sweep()
    {
        cache.Sweep();
        atms.RecomputeAll();
    }
}

public static class MonitoringServiceCollectionExtensions
{
    /// <summary>
    /// Registers the monitoring engine and its two hosted services. Requires <c>AddAtm360DeviceAdapters</c> (for <see cref="IDeviceFactory"/>),
    /// which in turn requires <c>AddAtm360Xfs</c>. Replace <see cref="IDeviceInventory"/> and <see cref="IMaintenanceWindowProvider"/> to source them elsewhere.
    /// </summary>
    public static IServiceCollection AddAtm360Monitoring(this IServiceCollection services, Action<MonitoringOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<MonitoringOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMaintenanceWindowProvider, NoMaintenanceWindows>();
        services.TryAddSingleton<IDeviceInventory, OptionsDeviceInventory>();
        services.TryAddSingleton(new DeviceHealthCalculator());
        services.TryAddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MonitoringOptions>>().Value;
            return new DeviceStateCache(sp.GetRequiredService<DeviceHealthCalculator>(), o.StaleAfterFor, sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(sp => new AtmStateAggregator(sp.GetRequiredService<IOptions<MonitoringOptions>>().Value, sp.GetRequiredService<IMaintenanceWindowProvider>()));
        services.TryAddSingleton(sp => new AtmStateTracker(sp.GetRequiredService<DeviceStateCache>(), sp.GetRequiredService<AtmStateAggregator>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IDeviceStateReader>(sp => sp.GetRequiredService<DeviceStateCache>());
        services.TryAddSingleton<IAtmStateReader>(sp => sp.GetRequiredService<AtmStateTracker>());
        services.TryAddSingleton<DeviceMonitoringService>();
        services.TryAddSingleton<IDeviceMonitoringService>(sp => sp.GetRequiredService<DeviceMonitoringService>());
        services.AddHostedService(sp => sp.GetRequiredService<DeviceMonitoringService>());
        services.AddHostedService<StalenessWorker>();
        return services;
    }
}
