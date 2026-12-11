using System.Text.RegularExpressions;
using Atm360.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace Atm360.Integrations;

public enum IntegrationKind
{
    AlertRaised,
    AlertEscalated,
    AlertResolved,

    /// <summary>A remote operations command failed, timed out, or was refused. Not a customer-data event.</summary>
    CommandOutcome,

    /// <summary>A prohibited command was blocked, or an emergency override was used or denied.</summary>
    SecurityBlock,
}

/// <summary>
/// What leaves ATM360. Deliberately small and typed: terminal, region, severity, a category, and short text that has been through redaction. No free-form attributes, no device
/// payloads, nothing from a journal. <see cref="Create"/> is the only way to build one, so the text is always scrubbed and clipped.
/// </summary>
public sealed record IntegrationEvent
{
    public required Guid Id { get; init; }

    public required IntegrationKind Kind { get; init; }

    public required DateTimeOffset AtUtc { get; init; }

    public required string TerminalId { get; init; }

    public string? Region { get; init; }

    /// <summary>Info, Warning, Minor, Major or Critical.</summary>
    public required string Severity { get; init; }

    /// <summary>The alert type or command type.</summary>
    public required string Category { get; init; }

    public required string Title { get; init; }

    public required string Summary { get; init; }

    public Guid? CorrelationId { get; init; }

    /// <summary>One ticket per terminal and category.</summary>
    public string TicketKey => TerminalId + "|" + Category;

    public static IntegrationEvent Create(IntegrationKind kind, DateTimeOffset at, string terminalId, string? region, string severity, string category, string title, string summary, Guid? correlation = null, Guid? id = null) =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
            Kind = kind,
            AtUtc = at,
            TerminalId = Clip(terminalId, 64),
            Region = region is null ? null : Clip(region, 64),
            Severity = Severities.Contains(severity) ? severity : "Warning",
            Category = Clip(category, 80),
            Title = Clip(Redactor.Scrub(title), 200),
            Summary = Clip(Redactor.Scrub(summary), 1000),
            CorrelationId = correlation,
        };

    public static readonly IReadOnlyList<string> Severities = ["Info", "Warning", "Minor", "Major", "Critical"];

    public static int Rank(string severity) => Severities.ToList().IndexOf(severity);

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}

public sealed record SendOutcome(bool Ok, bool Permanent, string? Error)
{
    public static SendOutcome Success { get; } = new(true, false, null);

    public static SendOutcome Retry(string error) => new(false, false, error);

    public static SendOutcome Fail(string error) => new(false, true, error);
}

public interface IConnector
{
    string Name { get; }

    string Type { get; }

    Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct);
}

/// <summary>Where secrets come from: configuration backed by environment variables or a vault, never a file the repository holds.</summary>
public interface ISecretStore
{
    string? Get(string name);
}

public sealed class ConfigurationSecretStore(IConfiguration configuration) : ISecretStore
{
    public string? Get(string name) => configuration[$"RemoteOperations:Integrations:Secrets:{name}"];
}

public sealed class ConnectorOptions
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Teams, ServiceNow, Remedy, Splunk, AzureMonitor, Syslog, Email or Webhook.</summary>
    public string Type { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>Base address (https) or, for Syslog, host.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The address's host must be one of these (exact, or "*.example.com"). Empty is refused: an integration cannot be pointed at an arbitrary host.</summary>
    public List<string> AllowedHosts { get; set; } = [];

    /// <summary>Alerts and events below this severity are not sent.</summary>
    public string MinSeverity { get; set; } = "Minor";

    /// <summary>Empty means every kind.</summary>
    public List<IntegrationKind> Kinds { get; set; } = [];

    /// <summary>Role name to secret name (never the secret): token, user, password, clientId, clientSecret, key.</summary>
    public Dictionary<string, string> SecretNames { get; set; } = [];

    /// <summary>Type-specific non-secret settings: port, protocol, from, to, tenant, stream, dcr, form, ...</summary>
    public Dictionary<string, string> Settings { get; set; } = [];

    public bool Wants(IntegrationEvent e) =>
        (Kinds.Count == 0 || Kinds.Contains(e.Kind)) && IntegrationEvent.Rank(e.Severity) >= Math.Max(0, IntegrationEvent.Rank(MinSeverity));

    public string Setting(string key, string fallback = "") => Settings.GetValueOrDefault(key, fallback);
}

public sealed class IntegrationOptions
{
    public const string SectionName = "RemoteOperations:Integrations";

    private static readonly string[] Types = ["Teams", "ServiceNow", "Remedy", "Splunk", "AzureMonitor", "Syslog", "Email", "Webhook"];
    private static readonly Regex NamePattern = new("^[A-Za-z0-9_.-]{1,40}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public bool Enabled { get; set; }

    public int QueueCapacity { get; set; } = 1000;

    public int MaxAttempts { get; set; } = 6;

    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public List<ConnectorOptions> Connectors { get; set; } = [];

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (!Enabled)
        {
            return e;
        }

        if (QueueCapacity < 10 || MaxAttempts < 1)
        {
            e.Add("Integrations:QueueCapacity must be at least 10 and MaxAttempts at least 1.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in Connectors.Where(c => c.Enabled))
        {
            if (!NamePattern.IsMatch(c.Name) || !names.Add(c.Name))
            {
                e.Add($"Integrations connector name '{Short(c.Name)}' is missing, invalid or duplicated.");
            }

            if (!Types.Contains(c.Type, StringComparer.OrdinalIgnoreCase))
            {
                e.Add($"Integrations connector '{Short(c.Name)}' has unknown type '{Short(c.Type)}'.");
                continue;
            }

            if (!IntegrationEvent.Severities.Contains(c.MinSeverity))
            {
                e.Add($"Integrations connector '{Short(c.Name)}' has an invalid MinSeverity.");
            }

            var needsUrl = !c.Type.Equals("Email", StringComparison.OrdinalIgnoreCase);
            if (needsUrl)
            {
                if (c.AllowedHosts.Count == 0)
                {
                    e.Add($"Integrations connector '{Short(c.Name)}' needs AllowedHosts.");
                }

                if (c.Type.Equals("Syslog", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(c.Url) || !EndpointPolicy.HostAllowed(c.Url, c.AllowedHosts))
                    {
                        e.Add($"Integrations connector '{Short(c.Name)}': the Syslog host is missing or not in AllowedHosts.");
                    }
                }
                else if (!EndpointPolicy.TryCheck(c.Url, c.AllowedHosts, out var why))
                {
                    e.Add($"Integrations connector '{Short(c.Name)}': {why}");
                }
            }
            else if (c.Setting("host").Length == 0 || c.Setting("from").Length == 0 || c.Setting("to").Length == 0)
            {
                e.Add($"Integrations connector '{Short(c.Name)}' (Email) needs Settings host, from and to.");
            }

            if (c.Type.Equals("ServiceNow", StringComparison.OrdinalIgnoreCase) && !(c.SecretNames.ContainsKey("token") || (c.SecretNames.ContainsKey("user") && c.SecretNames.ContainsKey("password"))))
            {
                e.Add($"Integrations connector '{Short(c.Name)}' (ServiceNow) needs a token, or a user and password, secret name.");
            }
        }

        return e;
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] : s;
}

/// <summary>Where a connector may send. HTTPS only, no user info, no redirects (the HTTP client is built that way), and the host must be named in the connector's allow-list.</summary>
public static class EndpointPolicy
{
    public static bool TryCheck(string url, IReadOnlyList<string> allowedHosts, out string why)
    {
        why = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
        {
            why = "the address is not an absolute https URL.";
            return false;
        }

        if (!string.IsNullOrEmpty(u.UserInfo))
        {
            why = "the address must not contain credentials.";
            return false;
        }

        if (!HostAllowed(u.Host, allowedHosts))
        {
            why = $"host '{(u.Host.Length > 60 ? u.Host[..60] : u.Host)}' is not in AllowedHosts.";
            return false;
        }

        return true;
    }

    public static bool HostAllowed(string hostOrUrl, IReadOnlyList<string> allowedHosts)
    {
        var host = Uri.TryCreate(hostOrUrl, UriKind.Absolute, out var u) ? u.Host : hostOrUrl;
        return allowedHosts.Any(a => a.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(a[1..], StringComparison.OrdinalIgnoreCase) && host.Length > a.Length - 1
            : string.Equals(host, a, StringComparison.OrdinalIgnoreCase));
    }
}
