using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Atm360.RemoteOperations;

namespace Atm360.Integrations;

public sealed record TicketCreated(SendOutcome Outcome, string? Reference);

/// <summary>One ticket system. The lifecycle (create once, update, resolve) is driven by <see cref="TicketingConnector"/>, so each system only says how to do the three calls.</summary>
public interface ITicketSystem
{
    string Name { get; }

    string Type { get; }

    /// <summary>Creates a ticket, or returns the reference of an open one that already carries this key.</summary>
    Task<TicketCreated> CreateAsync(IntegrationEvent e, string hint, CancellationToken ct);

    Task<SendOutcome> UpdateAsync(string reference, IntegrationEvent e, string note, bool raisePriority, CancellationToken ct);

    Task<SendOutcome> ResolveAsync(string reference, IntegrationEvent e, string note, CancellationToken ct);
}

/// <summary>The terminal-and-category to ticket reference map. In memory here: after a restart the map is empty, which the ticket systems cover by looking for an open ticket with the same key.</summary>
public interface ITicketMap
{
    string? Get(string key);

    void Set(string key, string reference);

    void Remove(string key);

    int Count { get; }
}

public sealed class InMemoryTicketMap : ITicketMap
{
    private readonly ConcurrentDictionary<string, string> _map = new(StringComparer.Ordinal);

    public int Count => _map.Count;

    public string? Get(string key) => _map.GetValueOrDefault(key);

    public void Set(string key, string reference) => _map[key] = reference;

    public void Remove(string key) => _map.TryRemove(key, out _);
}

/// <summary>
/// Incident correlation and recovery tracking: the first raise for a terminal and category opens one ticket, repeats and escalations add a note (and raise priority),
/// and a resolve closes it. Events that are not alerts only add a note to an open ticket. A resolve with no known ticket is ignored.
/// </summary>
public sealed class TicketingConnector(ITicketSystem system, ITicketMap map, RootCauseAdvisor advisor) : IConnector
{
    public string Name => system.Name;

    public string Type => system.Type;

    public async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        var key = system.Name + "/" + e.TicketKey;
        var existing = map.Get(key);
        switch (e.Kind)
        {
            case IntegrationKind.AlertRaised:
            case IntegrationKind.AlertEscalated:
                if (existing is null)
                {
                    var created = await system.CreateAsync(e, advisor.Advise(e.Category), ct);
                    if (created.Outcome.Ok && created.Reference is not null)
                    {
                        map.Set(key, created.Reference);
                    }

                    return created.Outcome;
                }

                return await system.UpdateAsync(existing, e, e.Kind == IntegrationKind.AlertEscalated ? "Escalated: " + e.Summary : "Alert raised again: " + e.Summary, e.Kind == IntegrationKind.AlertEscalated, ct);

            case IntegrationKind.AlertResolved:
                if (existing is null)
                {
                    return SendOutcome.Success;
                }

                var r = await system.ResolveAsync(existing, e, "Recovered automatically: " + e.Summary, ct);
                if (r.Ok || r.Permanent)
                {
                    map.Remove(key);
                }

                return r;

            default:
                return existing is null ? SendOutcome.Success : await system.UpdateAsync(existing, e, $"{e.Kind}: {e.Title}. {e.Summary}", false, ct);
        }
    }
}

/// <summary>
/// Root cause investigation aid: for an alert type, which read-only diagnostics commands to run first. It only names catalogue commands that are Level 1, so a ticket never
/// suggests a restart. A person (or a later phase) decides what to run.
/// </summary>
public sealed class RootCauseAdvisor(CommandCatalogue catalogue)
{
    private static readonly Dictionary<string, string[]> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ServiceStopped"] = ["services.list", "services.config.collect", "logs.collect"],
        ["ApplicationDown"] = ["apps.status", "logs.collect"],
        ["XfsManagerMissing"] = ["device.inventory", "logs.collect"],
        ["NetworkDown"] = ["network.diagnostics", "health.snapshot"],
        ["CpuHigh"] = ["health.snapshot", "services.list"],
        ["MemoryLow"] = ["health.snapshot", "services.list"],
        ["DiskLow"] = ["health.snapshot", "logs.collect"],
        ["DiskCritical"] = ["health.snapshot", "logs.collect"],
        ["SelfHealingEscalated"] = ["evidence.collect", "services.list", "health.snapshot"],
        ["VynamicViewDown"] = ["apps.status", "services.list", "logs.collect"],
        ["VynamicViewIncompatible"] = ["apps.status", "device.inventory"],
    };

    public string Advise(string category)
    {
        var steps = (Map.TryGetValue(category, out var s) ? s : ["health.snapshot", "hardware.status.snapshot", "logs.collect"])
            .Where(t => catalogue.Find(t) is { Level: RiskLevel.Level1 }).ToArray();
        return "Suggested read-only diagnostics, in order: " + string.Join(", ", steps) + ". Collect evidence before any restart.";
    }
}

internal static class TicketMapping
{
    public static (string Impact, string Urgency) ServiceNow(string severity) => severity switch
    {
        "Critical" => ("1", "1"),
        "Major" => ("2", "1"),
        "Minor" => ("2", "2"),
        _ => ("3", "3"),
    };
}

/// <summary>
/// ServiceNow Table API (incident). Create looks for an open incident with the same correlation_id first, so a restart that lost the ticket map does not open duplicates.
/// Authentication is a bearer token, or basic auth with a service account whose role is limited to incident create and update.
/// </summary>
public sealed class ServiceNowSystem(ConnectorOptions options, HttpClient http, ISecretStore secrets) : ITicketSystem
{
    public string Name => options.Name;

    public string Type => options.Type;

    public async Task<TicketCreated> CreateAsync(IntegrationEvent e, string hint, CancellationToken ct)
    {
        var key = "atm360:" + e.TicketKey;
        var found = await SendAsync(HttpMethod.Get, $"/api/now/table/incident?sysparm_query={Uri.EscapeDataString("correlation_id=" + key + "^active=true")}&sysparm_limit=1&sysparm_fields=sys_id", null, ct);
        if (!found.Outcome.Ok)
        {
            return new TicketCreated(found.Outcome, null);
        }

        var existing = FirstSysId(found.Body);
        if (existing is not null)
        {
            return new TicketCreated(SendOutcome.Success, existing);
        }

        var (impact, urgency) = TicketMapping.ServiceNow(e.Severity);
        var created = await SendAsync(HttpMethod.Post, "/api/now/table/incident", new Dictionary<string, string>
        {
            ["short_description"] = $"[ATM360] {e.Title} - {e.TerminalId}",
            ["description"] = $"{e.Summary}\n\nATM: {e.TerminalId}\nRegion: {e.Region}\nSeverity: {e.Severity}\nCategory: {e.Category}\n\n{hint}",
            ["impact"] = impact,
            ["urgency"] = urgency,
            ["correlation_id"] = key,
            ["category"] = options.Setting("category", "Hardware"),
            ["assignment_group"] = options.Setting("assignmentGroup"),
            ["cmdb_ci"] = options.Setting("ci"),
        }.Where(p => p.Value.Length > 0).ToDictionary(), ct);
        if (!created.Outcome.Ok)
        {
            return new TicketCreated(created.Outcome, null);
        }

        var id = SysIdOf(created.Body);
        return id is null ? new TicketCreated(SendOutcome.Fail("ServiceNow did not return an incident id."), null) : new TicketCreated(SendOutcome.Success, id);
    }

    public async Task<SendOutcome> UpdateAsync(string reference, IntegrationEvent e, string note, bool raisePriority, CancellationToken ct)
    {
        var body = new Dictionary<string, string> { ["work_notes"] = note };
        if (raisePriority)
        {
            var (impact, urgency) = TicketMapping.ServiceNow(e.Severity);
            body["impact"] = impact;
            body["urgency"] = urgency;
        }

        return (await SendAsync(HttpMethod.Patch, "/api/now/table/incident/" + Uri.EscapeDataString(reference), body, ct)).Outcome;
    }

    public async Task<SendOutcome> ResolveAsync(string reference, IntegrationEvent e, string note, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Patch, "/api/now/table/incident/" + Uri.EscapeDataString(reference),
            new Dictionary<string, string> { ["state"] = "6", ["close_code"] = options.Setting("closeCode", "Solved (Permanently)"), ["close_notes"] = note, ["work_notes"] = note }, ct)).Outcome;

    private async Task<(SendOutcome Outcome, string? Body)> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var url = options.Url.TrimEnd('/') + path;
        if (!EndpointPolicy.TryCheck(url, options.AllowedHosts, out _))
        {
            return (SendOutcome.Fail("The destination is not allowed for this connector."), null);
        }

        using var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (options.SecretNames.TryGetValue("token", out var t) && secrets.Get(t) is { Length: > 0 } token)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else if (options.SecretNames.TryGetValue("user", out var u) && options.SecretNames.TryGetValue("password", out var p) && secrets.Get(u) is { Length: > 0 } user && secrets.Get(p) is { } pass)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass)));
        }
        else
        {
            return (SendOutcome.Retry("ServiceNow credentials are not configured."), null);
        }

        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        try
        {
            using var res = await http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            return (HttpConnector.Classify(res.StatusCode), text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (SendOutcome.Retry(ex.GetType().Name), null);
        }
    }

    internal static string? FirstSysId(string? json)
    {
        try
        {
            using var d = JsonDocument.Parse(json ?? "{}");
            return d.RootElement.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() > 0 && r[0].TryGetProperty("sys_id", out var s) ? s.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? SysIdOf(string? json)
    {
        try
        {
            using var d = JsonDocument.Parse(json ?? "{}");
            return d.RootElement.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("sys_id", out var s) ? s.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// BMC Remedy / Helix ITSM REST. UNVERIFIED: the request shapes below follow BMC's documented AR System REST API for the HPD:IncidentInterface forms but have never run against a
/// Remedy server, and sites customise these forms. Form names and the status values are configurable in Settings; test against the site's development instance before enabling.
/// Remedy has no correlation lookup here, so after a restart that loses the ticket map a new ticket can be opened for an alert that already has one.
/// </summary>
public sealed class RemedySystem(ConnectorOptions options, HttpClient http, ISecretStore secrets, TimeProvider time) : ITicketSystem
{
    private string? _jwt;
    private DateTimeOffset _jwtExpires;

    public string Name => options.Name;

    public string Type => options.Type;

    public async Task<TicketCreated> CreateAsync(IntegrationEvent e, string hint, CancellationToken ct)
    {
        var (urgency, impact) = e.Severity switch { "Critical" => (1, 1), "Major" => (2, 2), "Minor" => (3, 3), _ => (4, 4) };
        var values = new Dictionary<string, object>
        {
            ["Description"] = $"[ATM360] {e.Title} - {e.TerminalId}",
            ["Detailed_Decription"] = $"{e.Summary}\n\nATM: {e.TerminalId}\nRegion: {e.Region}\nSeverity: {e.Severity}\n\n{hint}",
            ["Impact"] = impact,
            ["Urgency"] = urgency,
            ["Reported Source"] = "Systems Management",
            ["Service_Type"] = "Infrastructure Event",
            ["z1D_Action"] = "CREATE",
        };
        var res = await SendAsync(HttpMethod.Post, "/api/arsys/v1/entry/" + Uri.EscapeDataString(options.Setting("createForm", "HPD:IncidentInterface_Create")), new { values }, ct);
        if (!res.Outcome.Ok)
        {
            return new TicketCreated(res.Outcome, null);
        }

        var id = res.Location?.Split('/').LastOrDefault();
        return string.IsNullOrEmpty(id) ? new TicketCreated(SendOutcome.Fail("Remedy did not return an entry id."), null) : new TicketCreated(SendOutcome.Success, id.Trim('\''));
    }

    public async Task<SendOutcome> UpdateAsync(string reference, IntegrationEvent e, string note, bool raisePriority, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Put, EntryPath(reference), new { values = new Dictionary<string, object> { ["Detailed_Decription"] = note } }, ct)).Outcome;

    public async Task<SendOutcome> ResolveAsync(string reference, IntegrationEvent e, string note, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Put, EntryPath(reference), new { values = new Dictionary<string, object> { ["Status"] = options.Setting("resolvedStatus", "Resolved"), ["Resolution"] = note } }, ct)).Outcome;

    private string EntryPath(string reference) => $"/api/arsys/v1/entry/{Uri.EscapeDataString(options.Setting("updateForm", "HPD:IncidentInterface"))}/{Uri.EscapeDataString(reference)}";

    private async Task<(SendOutcome Outcome, string? Location)> SendAsync(HttpMethod method, string path, object body, CancellationToken ct)
    {
        var url = options.Url.TrimEnd('/') + path;
        if (!EndpointPolicy.TryCheck(url, options.AllowedHosts, out _))
        {
            return (SendOutcome.Fail("The destination is not allowed for this connector."), null);
        }

        var jwt = await LoginAsync(ct);
        if (jwt.Outcome is not null)
        {
            return (jwt.Outcome, null);
        }

        using var req = new HttpRequestMessage(method, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("Authorization", "AR-JWT " + jwt.Value);
        try
        {
            using var res = await http.SendAsync(req, ct);
            if ((int)res.StatusCode == 401)
            {
                _jwt = null;
                return (SendOutcome.Retry("HTTP 401"), null);
            }

            return (HttpConnector.Classify(res.StatusCode), res.Headers.Location?.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (SendOutcome.Retry(ex.GetType().Name), null);
        }
    }

    private async Task<(string? Value, SendOutcome? Outcome)> LoginAsync(CancellationToken ct)
    {
        if (_jwt is not null && time.GetUtcNow() < _jwtExpires)
        {
            return (_jwt, null);
        }

        var user = options.SecretNames.TryGetValue("user", out var u) ? secrets.Get(u) : null;
        var pass = options.SecretNames.TryGetValue("password", out var p) ? secrets.Get(p) : null;
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
        {
            return (null, SendOutcome.Retry("Remedy credentials are not configured."));
        }

        var url = options.Url.TrimEnd('/') + "/api/jwt/login";
        if (!EndpointPolicy.TryCheck(url, options.AllowedHosts, out _))
        {
            return (null, SendOutcome.Fail("The destination is not allowed for this connector."));
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = user, ["password"] = pass }) };
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var c = HttpConnector.Classify(res.StatusCode);
                return (null, c.Permanent ? SendOutcome.Fail("Remedy login refused: " + c.Error) : SendOutcome.Retry("Remedy login failed: " + c.Error));
            }

            _jwt = (await res.Content.ReadAsStringAsync(ct)).Trim();
            _jwtExpires = time.GetUtcNow().AddMinutes(50);
            return (_jwt, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (null, SendOutcome.Retry("Remedy login failed: " + ex.GetType().Name));
        }
    }
}
