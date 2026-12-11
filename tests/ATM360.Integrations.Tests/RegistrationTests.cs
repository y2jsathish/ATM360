using Atm360.Integrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Atm360.Integrations.Tests;

public class RegistrationTests
{
    private static ServiceCollection Services(IConfiguration c, out bool on)
    {
        var s = new ServiceCollection();
        s.AddSingleton(typeof(ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
        s.AddSingleton(c);
        on = s.AddAtm360Integrations(c);
        return s;
    }

    private static IConfiguration Cfg(Dictionary<string, string?> d) => new ConfigurationBuilder().AddInMemoryCollection(d).Build();

    [Fact]
    public void Off_by_default_registers_a_publisher_that_does_nothing()
    {
        var s = Services(Cfg([]), out var on);
        Assert.False(on);
        using var p = s.BuildServiceProvider();
        Assert.IsType<NullIntegrationPublisher>(p.GetRequiredService<IIntegrationPublisher>());
    }

    [Fact]
    public void Enabled_builds_every_connector_type()
    {
        var d = new Dictionary<string, string?> { ["RemoteOperations:Integrations:Enabled"] = "true" };
        var i = 0;
        void Add(string type, string url, string host, params (string K, string V)[] extra)
        {
            var b = $"RemoteOperations:Integrations:Connectors:{i++}:";
            d[b + "Name"] = type.ToLowerInvariant();
            d[b + "Type"] = type;
            d[b + "Url"] = url;
            d[b + "AllowedHosts:0"] = host;
            foreach (var (k, v) in extra)
            {
                d[b + k] = v;
            }
        }

        Add("Teams", "https://a.webhook.office.com/x", "*.webhook.office.com");
        Add("Webhook", "https://hooks.bank.example/x", "hooks.bank.example");
        Add("Splunk", "https://splunk.bank.example:8088", "splunk.bank.example");
        Add("AzureMonitor", "https://d.ingest.monitor.azure.com", "*.ingest.monitor.azure.com");
        Add("Syslog", "siem.bank.example", "siem.bank.example");
        Add("ServiceNow", "https://bank.service-now.com", "bank.service-now.com", ("SecretNames:token", "snow"));
        Add("Remedy", "https://remedy.bank.example", "remedy.bank.example");
        var m = $"RemoteOperations:Integrations:Connectors:{i}:";
        d[m + "Name"] = "mail";
        d[m + "Type"] = "Email";
        d[m + "Settings:host"] = "smtp.bank.example";
        d[m + "Settings:from"] = "atm360@bank.example";
        d[m + "Settings:to"] = "ops@bank.example";

        var s = Services(Cfg(d), out var on);
        Assert.True(on);
        using var p = s.BuildServiceProvider();
        var disp = p.GetRequiredService<IntegrationDispatcher>();
        Assert.Equal(8, disp.Status().Count);
        Assert.Same(disp, p.GetRequiredService<IIntegrationPublisher>());
    }

    [Fact]
    public void A_bad_configuration_stops_startup_with_the_reason()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Services(Cfg(new()
        {
            ["RemoteOperations:Integrations:Enabled"] = "true",
            ["RemoteOperations:Integrations:Connectors:0:Name"] = "t",
            ["RemoteOperations:Integrations:Connectors:0:Type"] = "Teams",
            ["RemoteOperations:Integrations:Connectors:0:Url"] = "http://insecure.example/x",
            ["RemoteOperations:Integrations:Connectors:0:AllowedHosts:0"] = "insecure.example",
        }), out _));
        Assert.Contains("https", ex.Message);
    }
}
