using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Engine;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the alert engine, notification dispatcher and senders when Alerting:Enabled is true. The engine connects with
    /// ConnectionStrings:Worker, which must log in as a member of atm360_worker (not as the API's login). Returns whether it was enabled.
    /// </summary>
    public static bool AddAtm360Alerting<TSink>(this IServiceCollection services, IConfiguration configuration)
        where TSink : class, IAlertChangeSink
    {
        var o = configuration.GetSection(AlertingOptions.SectionName).Get<AlertingOptions>() ?? new AlertingOptions();
        if (!o.Enabled)
        {
            return false;
        }

        var errors = o.Validate();
        var cs = configuration.GetConnectionString("Worker");
        if (string.IsNullOrWhiteSpace(cs))
        {
            errors = [.. errors, "ConnectionStrings:Worker is required when Alerting:Enabled is true (a login in role atm360_worker)."];
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Alerting configuration is invalid: " + string.Join(" ", errors));
        }

        services.AddSingleton(Options.Create(o));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new AlertStore(cs!, o.CheckpointName));
        services.AddSingleton<EngineStatus>();
        services.AddSingleton<IAlertChangeSink, TSink>();
        services.AddSingleton<AlertProcessor>();
        services.AddSingleton<ISecretProvider, ConfigurationSecretProvider>();
        services.AddSingleton<ISmtpTransport, SmtpTransport>();
        services.AddSingleton<INotificationSender, EmailSender>();
        services.AddSingleton<INotificationSender>(sp => new WebhookSender(
            new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = sp.GetRequiredService<IOptions<AlertingOptions>>().Value.Dispatch.WebhookTimeout },
            sp.GetRequiredService<ISecretProvider>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IHostedService>(sp => new AlertEngineService(cs!, sp.GetRequiredService<AlertProcessor>(),
            sp.GetRequiredService<IOptions<AlertingOptions>>(), sp.GetRequiredService<EngineStatus>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AlertEngineService>>()));
        services.AddSingleton<IHostedService>(sp => new NotificationDispatcher(sp.GetRequiredService<AlertStore>(), sp.GetServices<INotificationSender>(),
            sp.GetRequiredService<IOptions<AlertingOptions>>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<NotificationDispatcher>>()));
        services.AddHealthChecks().AddCheck<AlertingHealthCheck>("alerting", tags: ["ready"]);
        services.AddSingleton<AlertingHealthCheck>();
        return true;
    }
}
