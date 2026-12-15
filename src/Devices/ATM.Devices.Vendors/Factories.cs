using Atm360.Xfs;
using Atm360.Xfs.Platform.Discovery;
using Atm360.Xfs.Platform.Negotiation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Atm360.Devices.Vendors;

/// <summary>Factory pattern: picks the adapter for a vendor, or detects it.</summary>
public interface IVendorAdapterFactory
{
    IReadOnlyCollection<IVendorAdapter> Adapters { get; }

    /// <summary>Returns the adapter for the vendor. Unknown vendors resolve to the generic XFS adapter.</summary>
    IVendorAdapter Get(VendorType vendor);

    /// <summary>
    /// Detects the vendor from provider descriptions. No match, or more than one match, returns the generic adapter:
    /// guessing wrongly would apply the wrong vendor's extension rules.
    /// </summary>
    IVendorAdapter Detect(XfsVersionInfo? service, XfsVersionInfo? spi);
}

public sealed class VendorAdapterFactory : IVendorAdapterFactory
{
    private readonly Dictionary<VendorType, IVendorAdapter> _byVendor;

    public VendorAdapterFactory(IEnumerable<IVendorAdapter> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        Adapters = [.. adapters];
        _byVendor = Adapters.ToDictionary(a => a.Vendor);
        if (!_byVendor.ContainsKey(VendorType.GenericXfs))
        {
            throw new InvalidOperationException("The generic XFS adapter must be registered; it is the fallback for unknown vendors.");
        }
    }

    public IReadOnlyCollection<IVendorAdapter> Adapters { get; }

    public IVendorAdapter Get(VendorType vendor) =>
        _byVendor.TryGetValue(vendor, out var adapter) ? adapter : _byVendor[VendorType.GenericXfs];

    public IVendorAdapter Detect(XfsVersionInfo? service, XfsVersionInfo? spi)
    {
        var matches = Adapters.Where(a => a.Vendor != VendorType.GenericXfs && a.Matches(service, spi)).ToList();
        return matches.Count == 1 ? matches[0] : _byVendor[VendorType.GenericXfs];
    }
}

/// <summary>Opens the XFS sessions a device needs and wraps them in the right vendor's device implementation.</summary>
public interface IDeviceFactory
{
    Task<IATMDevice> CreateAsync(DeviceDescriptor descriptor, CancellationToken cancellationToken = default);
}

/// <summary>
/// Opens the sessions and builds the device. When the shared XFS platform is registered, the vendor profile found by discovery decides the
/// WFSOpen version attempts (the DN manager answers -47 to the default words) and, when the descriptor names no vendor, the vendor.
/// Without the platform the behaviour is the original single open with the default range.
/// </summary>
public sealed class XfsDeviceFactory(IXfsManager manager, IVendorAdapterFactory adapters, IXfsEnvironmentDiscovery? discovery = null, IXfsVersionNegotiator? negotiator = null) : IDeviceFactory
{
    private const XfsEventClass MonitoredEvents = XfsEventClass.System | XfsEventClass.Service | XfsEventClass.User;

    public async Task<IATMDevice> CreateAsync(DeviceDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var primaryClass = PrimaryClass(descriptor.DeviceClass);
        await manager.StartAsync(cancellationToken).ConfigureAwait(false);

        IXfsSession? session = null;
        IXfsSession? cashIn = null;
        try
        {
            session = await OpenAsync(descriptor.LogicalName, primaryClass, cancellationToken).ConfigureAwait(false);
            if (descriptor.DeviceClass == DeviceClass.CashRecycler && !string.IsNullOrWhiteSpace(descriptor.CashInLogicalName))
            {
                cashIn = await OpenAsync(descriptor.CashInLogicalName, XfsServiceClass.Cim, cancellationToken).ConfigureAwait(false);
            }

            var profile = discovery?.Discover().Profile;
            var adapter = descriptor.Vendor is { } explicitVendor
                ? adapters.Get(explicitVendor)
                : profile is not null && profile.Vendor != VendorType.GenericXfs
                    ? adapters.Get(profile.Vendor)
                    : adapters.Detect(session.ServiceVersion, session.SpiVersion);

            return adapter.CreateDevice(descriptor, session, cashIn, manager.Events, ownsSessions: true);
        }
        catch
        {
            if (cashIn is not null)
            {
                await cashIn.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (session is not null)
            {
                await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }
    }

    internal static XfsServiceClass PrimaryClass(DeviceClass deviceClass) => deviceClass switch
    {
        DeviceClass.CardReader => XfsServiceClass.Idc,
        DeviceClass.CashDispenser or DeviceClass.CashRecycler => XfsServiceClass.Cdm,
        DeviceClass.CashAcceptor => XfsServiceClass.Cim,
        DeviceClass.ReceiptPrinter => XfsServiceClass.Ptr,
        DeviceClass.PinPad => XfsServiceClass.Pin,
        DeviceClass.Siu => XfsServiceClass.Siu,
        _ => throw new NotSupportedException($"Device class {deviceClass} is not monitored."),
    };

    private async Task<IXfsSession> OpenSessionAsync(string logicalName, XfsServiceClass serviceClass, CancellationToken ct)
    {
        var profile = discovery?.Discover().Profile;
        if (negotiator is null || profile is null)
        {
            return await manager.OpenSessionAsync(new XfsOpenOptions { LogicalName = logicalName, ServiceClass = serviceClass }, ct).ConfigureAwait(false);
        }

        var result = await negotiator.NegotiateAsync(logicalName, profile.OpenVersionAttempts, (range, token) =>
            manager.OpenSessionAsync(new XfsOpenOptions { LogicalName = logicalName, ServiceClass = serviceClass, ServiceVersions = range }, token).AsTask(), ct).ConfigureAwait(false);
        return result.Value;
    }

    private async Task<IXfsSession> OpenAsync(string logicalName, XfsServiceClass serviceClass, CancellationToken ct)
    {
        var session = await OpenSessionAsync(logicalName, serviceClass, ct).ConfigureAwait(false);
        try
        {
            await session.RegisterAsync(MonitoredEvents, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}

public static class DeviceAdapterServiceCollectionExtensions
{
    /// <summary>
    /// Registers the adapters, the adapter factory and the device factory. Call <c>AddAtm360Xfs</c> as well: the device factory
    /// needs <see cref="IXfsManager"/>. Vendor profiles, layout and policy are tuned through <paramref name="configure"/>.
    /// </summary>
    public static IServiceCollection AddAtm360DeviceAdapters(this IServiceCollection services, Action<VendorAdapterOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<VendorAdapterOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVendorAdapter, DNAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVendorAdapter, NCRAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVendorAdapter, HyosungAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVendorAdapter, GRGAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVendorAdapter, OKIAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVendorAdapter, GenericXfsAdapter>());
        services.TryAddSingleton<IVendorAdapterFactory, VendorAdapterFactory>();
        services.TryAddSingleton<IDeviceFactory, XfsDeviceFactory>();
        return services;
    }
}
