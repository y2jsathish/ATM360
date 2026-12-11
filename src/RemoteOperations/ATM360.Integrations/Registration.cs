using Atm360.RemoteOperations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.Integrations;

public static class IntegrationRegistration
{
    /// <summary>Registers the dispatcher and the configured connectors when <c>RemoteOperations:Integrations:Enabled</c>. Otherwise registers a publisher that does nothing, so callers need no checks. Returns whether it is on.</summary>
    public static bool AddAtm360Integrations(this IServiceCollection services, IConfiguration configuration)
    {
        var o = new IntegrationOptions();
        configuration.GetSection(IntegrationOptions.SectionName).Bind(o);
        if (!o.Enabled)
        {
            services.TryAddSingleton<IIntegrationPublisher, NullIntegrationPublisher>();
            return false;
        }

        var errors = o.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid RemoteOperations:Integrations configuration: " + string.Join(" ", errors));
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(o);
        services.TryAddSingleton<ISecretStore, ConfigurationSecretStore>();
        services.TryAddSingleton<ISyslogTransport, SocketSyslogTransport>();
        services.TryAddSingleton<ISmtpSender, SmtpClientSender>();
        services.TryAddSingleton<ITicketMap, InMemoryTicketMap>();
        services.TryAddSingleton(sp => new RootCauseAdvisor(sp.GetService<CommandCatalogue>() ?? CommandCatalogue.Default));
        services.AddSingleton(sp => new IntegrationDispatcher(o, BuildConnectors(o, sp), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<IntegrationDispatcher>>()));
        services.AddSingleton<IIntegrationPublisher>(sp => sp.GetRequiredService<IntegrationDispatcher>());
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<IntegrationDispatcher>());
        return true;
    }

    internal static IReadOnlyList<(IConnector, ConnectorOptions)> BuildConnectors(IntegrationOptions o, IServiceProvider sp)
    {
        var secrets = sp.GetRequiredService<ISecretStore>();
        var time = sp.GetRequiredService<TimeProvider>();
        var list = new List<(IConnector, ConnectorOptions)>();
        foreach (var c in o.Connectors.Where(c => c.Enabled))
        {
            HttpClient Client() => HttpConnector.CreateClient(o.RequestTimeout);
            IConnector connector = c.Type.ToUpperInvariant() switch
            {
                "WEBHOOK" => new WebhookConnector(c, Client(), secrets, time),
                "TEAMS" => new TeamsConnector(c, Client(), secrets, time),
                "SPLUNK" => new SplunkConnector(c, Client(), secrets, time),
                "AZUREMONITOR" => new AzureMonitorConnector(c, Client(), secrets, time),
                "SYSLOG" => new SyslogConnector(c, sp.GetRequiredService<ISyslogTransport>()),
                "EMAIL" => new EmailConnector(c, sp.GetRequiredService<ISmtpSender>(), secrets),
                "SERVICENOW" => new TicketingConnector(new ServiceNowSystem(c, Client(), secrets), sp.GetRequiredService<ITicketMap>(), sp.GetRequiredService<RootCauseAdvisor>()),
                "REMEDY" => new TicketingConnector(new RemedySystem(c, Client(), secrets, time), sp.GetRequiredService<ITicketMap>(), sp.GetRequiredService<RootCauseAdvisor>()),
                _ => throw new InvalidOperationException($"Unknown connector type '{c.Type}'."),
            };
            list.Add((connector, c));
        }

        return list;
    }
}
