using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Atm360.Xfs.Core;

public static class XfsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the XFS framework: native API, message pump, event dispatcher, decoder registry and manager (all singletons).
    /// On Windows the real msxfs.dll binding is used; elsewhere resolving the manager throws <see cref="PlatformNotSupportedException"/>
    /// unless a test double has been registered for <see cref="IXfsNativeApi"/> and <see cref="IXfsMessagePump"/> first.
    /// </summary>
    public static IServiceCollection AddAtm360Xfs(this IServiceCollection services, Action<XfsOptions>? configure = null, Action<XfsNativeOptions>? configureNative = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new XfsOptions();
        configure?.Invoke(options);
        var nativeOptions = new XfsNativeOptions();
        configureNative?.Invoke(nativeOptions);

        services.TryAddSingleton(options);
        services.TryAddSingleton(nativeOptions);
        services.TryAddSingleton(new XfsEventDispatcherOptions());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<XfsEventDecoderRegistry>();
        services.TryAddSingleton(sp => new XfsEventDispatcher(
            sp.GetRequiredService<XfsEventDispatcherOptions>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ILogger<XfsEventDispatcher>>()));
        services.TryAddSingleton<IXfsNativeApi>(sp =>
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("The CEN/XFS native API is only available on Windows.");
            }

            return new XfsNativeApi(sp.GetRequiredService<XfsNativeOptions>());
        });
        services.TryAddSingleton<IXfsMessagePump>(_ =>
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("The XFS message pump is only available on Windows.");
            }

            return new Win32MessagePump();
        });
        services.TryAddSingleton<IXfsEventSource>(sp => sp.GetRequiredService<XfsEventDispatcher>());
        services.TryAddSingleton<XfsManager>(sp => new XfsManager(
            sp.GetRequiredService<IXfsNativeApi>(),
            sp.GetRequiredService<IXfsMessagePump>(),
            sp.GetRequiredService<XfsEventDispatcher>(),
            sp.GetRequiredService<XfsEventDecoderRegistry>(),
            sp.GetRequiredService<XfsOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<XfsManager>>()));
        services.TryAddSingleton<IXfsManager>(sp => sp.GetRequiredService<XfsManager>());
        return services;
    }
}
