using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.StatusProjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the status projection engine when StatusProjection:Enabled is true. It connects with ConnectionStrings:Worker (a login in atm360_worker).
    /// It refuses to start next to the Phase 16 sweep (StatusDerivation:Enabled), because two writers of the same columns would disagree.
    /// Register an <see cref="IStatusChangeSink"/> before calling this to receive transitions. Returns whether the engine was enabled.
    /// </summary>
    public static bool AddAtm360StatusProjection(this IServiceCollection services, IConfiguration configuration)
    {
        var o = configuration.GetSection(StatusProjectionOptions.SectionName).Get<StatusProjectionOptions>() ?? new StatusProjectionOptions();
        if (!o.Enabled)
        {
            return false;
        }

        var errors = o.Validate().ToList();
        var cs = configuration.GetConnectionString("Worker");
        if (string.IsNullOrWhiteSpace(cs))
        {
            errors.Add("ConnectionStrings:Worker is required when StatusProjection:Enabled is true (a login in role atm360_worker).");
        }

        if (configuration.GetValue<bool>("StatusDerivation:Enabled"))
        {
            errors.Add("StatusProjection:Enabled and StatusDerivation:Enabled cannot both be true: they write the same columns. Disable StatusDerivation.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Status projection configuration is invalid: " + string.Join(" ", errors));
        }

        services.AddSingleton(Options.Create(o));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IStatusChangeSink, NullStatusChangeSink>();
        services.AddSingleton(new StatusStore(cs!));
        services.AddSingleton<StatusProjectionState>();
        services.AddSingleton<IDeviceStateCalculator, DeviceStateCalculator>();
        services.AddSingleton<IATMStateCalculator, AtmStateCalculator>();
        services.AddSingleton<IHealthProjectionService, SqlHealthProjectionService>();
        services.AddSingleton<IStatusProjectionService, StatusProjectionService>();
        services.AddSingleton<IHostedService>(sp => new StatusProjectionWorker(cs!, sp.GetRequiredService<IStatusProjectionService>(), sp.GetRequiredService<StatusStore>(),
            sp.GetRequiredService<IOptions<StatusProjectionOptions>>(), sp.GetRequiredService<StatusProjectionState>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<StatusProjectionWorker>>()));
        services.AddSingleton<StatusProjectionHealthCheck>();
        services.AddHealthChecks().AddCheck<StatusProjectionHealthCheck>("status-projection", tags: ["ready"]);
        return true;
    }
}
