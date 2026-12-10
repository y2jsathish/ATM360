using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Health.Engine;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the health scoring service when HealthScoring:Enabled is true. It connects with ConnectionStrings:Worker, a login in atm360_worker.
    /// Returns whether it was enabled.
    /// </summary>
    public static bool AddAtm360HealthScoring(this IServiceCollection services, IConfiguration configuration)
    {
        var o = configuration.GetSection(HealthScoringOptions.SectionName).Get<HealthScoringOptions>() ?? new HealthScoringOptions();
        if (!o.Enabled)
        {
            return false;
        }

        var errors = o.Validate();
        var cs = configuration.GetConnectionString("Worker");
        if (string.IsNullOrWhiteSpace(cs))
        {
            errors = [.. errors, "ConnectionStrings:Worker is required when HealthScoring:Enabled is true (a login in role atm360_worker)."];
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Health scoring configuration is invalid: " + string.Join(" ", errors));
        }

        services.AddSingleton(Options.Create(o));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new HealthStore(cs!));
        services.AddSingleton<HealthStatus>();
        services.AddSingleton<HealthProcessor>();
        services.AddSingleton<IHostedService>(sp => new HealthScoringService(cs!, sp.GetRequiredService<HealthProcessor>(), sp.GetRequiredService<IOptions<HealthScoringOptions>>(),
            sp.GetRequiredService<HealthStatus>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<HealthScoringService>>()));
        services.AddSingleton<HealthScoringHealthCheck>();
        services.AddHealthChecks().AddCheck<HealthScoringHealthCheck>("health-scoring", tags: ["ready"]);
        return true;
    }
}
