using Atm360.Xfs.Platform.Configuration;
using Atm360.Xfs.Platform.Discovery;
using Atm360.Xfs.Platform.Negotiation;
using Atm360.Xfs.Platform.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Xfs.Platform;

public static class XfsPlatformServiceCollectionExtensions
{
    /// <summary>
    /// Registers profiles, the resolver, discovery and the negotiator. The caller supplies <see cref="XfsPlatformOptions"/> and an
    /// <see cref="IXfsFileProbe"/> (the host owns the file system). Options are validated here, so a bad config fails at start-up.
    /// </summary>
    public static IServiceCollection AddXfsPlatform(this IServiceCollection services, XfsPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = XfsPlatformOptionsValidator.Validate(options);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid Xfs configuration: " + string.Join(" ", errors));
        }

        services.TryAddSingleton(options);
        foreach (var profile in XfsVendorProfiles.All)
        {
            services.AddSingleton(profile);
        }

        services.TryAddSingleton<IXfsVendorProfileResolver>(sp => new XfsVendorProfileResolver(sp.GetServices<IXfsVendorProfile>()));
        services.TryAddSingleton<IXfsVersionNegotiator, XfsVersionNegotiator>();
        services.TryAddSingleton<IXfsEnvironmentDiscovery>(sp => new XfsEnvironmentDiscovery(
            sp.GetRequiredService<XfsPlatformOptions>(), sp.GetRequiredService<IXfsFileProbe>(), null,
            sp.GetRequiredService<IXfsVendorProfileResolver>(), sp.GetServices<IXfsVendorHintSource>(), sp.GetService<TimeProvider>()));
        return services;
    }
}
