using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atm360.Diagnostics;

namespace Atm360.Integrations;

/// <summary>Shared HTTP behaviour: the address was checked at start-up and is checked again per call, redirects are not followed (the client is built that way), and the status code decides retry or give up.</summary>
public abstract class HttpConnector(ConnectorOptions options, HttpClient http, ISecretStore secrets, TimeProvider time) : IConnector
{
    protected ConnectorOptions Options => options;

    protected HttpClient Http => http;

    protected ISecretStore Secrets => secrets;

    protected TimeProvider Time => time;

    public string Name => options.Name;

    public string Type => options.Type;

    public abstract Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct);

    protected string? Secret(string role) => options.SecretNames.TryGetValue(role, out var n) ? secrets.Get(n) : null;

    protected bool Allowed(string url) => EndpointPolicy.TryCheck(url, options.AllowedHosts, out _);

    protected async Task<(SendOutcome Outcome, HttpResponseMessage? Response)> PostAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (req.RequestUri is null || !Allowed(req.RequestUri.ToString()))
        {
            return (SendOutcome.Fail("The destination is not allowed for this connector."), null);
        }

        try
        {
            var res = await http.SendAsync(req, ct);
            return (Classify(res.StatusCode), res);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (SendOutcome.Retry(ex.GetType().Name), null);
        }
    }

    internal static SendOutcome Classify(HttpStatusCode status)
    {
        var code = (int)status;
        if (code is >= 200 and < 300)
        {
            return SendOutcome.Success;
        }

        var why = "HTTP " + code.ToString(CultureInfo.InvariantCulture);
        return code is 408 or 425 or 429 or >= 500 ? SendOutcome.Retry(why) : SendOutcome.Fail(why);
    }

    protected static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    /// <summary>The client every HTTP connector should use: no redirects, bounded connect and total time.</summary>
    public static HttpClient CreateClient(TimeSpan timeout) =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = timeout };
}

/// <summary>Signed JSON, same scheme as the alert webhook: HMAC-SHA256 over "timestamp.body".</summary>
public sealed class WebhookConnector(ConnectorOptions options, HttpClient http, ISecretStore secrets, TimeProvider time) : HttpConnector(options, http, secrets, time)
{
    public override async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(Payload(e));
        using var req = new HttpRequestMessage(HttpMethod.Post, Options.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var ts = Time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        req.Headers.Add("X-ATM360-Delivery", e.Id.ToString());
        req.Headers.Add("X-ATM360-Timestamp", ts);
        if (Options.SecretNames.ContainsKey("key"))
        {
            var key = Secret("key");
            if (string.IsNullOrEmpty(key))
            {
                return SendOutcome.Retry("The signing secret is not configured.");
            }

            req.Headers.Add("X-ATM360-Signature", "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(ts + "." + body))).ToLowerInvariant());
        }

        var (outcome, res) = await PostAsync(req, ct);
        res?.Dispose();
        return outcome;
    }

    internal static object Payload(IntegrationEvent e) => new
    {
        id = e.Id,
        kind = e.Kind.ToString(),
        atUtc = e.AtUtc,
        terminalId = e.TerminalId,
        region = e.Region,
        severity = e.Severity,
        category = e.Category,
        title = e.Title,
        summary = e.Summary,
        correlationId = e.CorrelationId,
    };
}

/// <summary>Microsoft Teams incoming webhook or Workflows URL, as an Adaptive Card. The webhook URL is the secret, so it comes from the secret store when a "url" secret name is set.</summary>
public sealed class TeamsConnector(ConnectorOptions options, HttpClient http, ISecretStore secrets, TimeProvider time) : HttpConnector(options, http, secrets, time)
{
    public override async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        var url = Options.SecretNames.ContainsKey("url") ? Secret("url") : Options.Url;
        if (string.IsNullOrEmpty(url))
        {
            return SendOutcome.Retry("The Teams webhook address is not configured.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(Card(e)) };
        var (outcome, res) = await PostAsync(req, ct);
        res?.Dispose();
        return outcome;
    }

    internal static object Card(IntegrationEvent e)
    {
        var colour = e.Kind == IntegrationKind.AlertResolved ? "Good" : e.Severity is "Critical" or "Major" ? "Attention" : "Warning";
        return new
        {
            type = "message",
            attachments = new[]
            {
                new
                {
                    contentType = "application/vnd.microsoft.card.adaptive",
                    content = new Dictionary<string, object>
                    {
                        ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                        ["type"] = "AdaptiveCard",
                        ["version"] = "1.4",
                        ["body"] = new object[]
                        {
                            new { type = "TextBlock", text = $"[ATM360] {Verb(e)}: {e.Title}", weight = "Bolder", size = "Medium", color = colour, wrap = true },
                            new { type = "FactSet", facts = new[] { new { title = "ATM", value = e.TerminalId }, new { title = "Region", value = e.Region ?? "-" }, new { title = "Severity", value = e.Severity }, new { title = "Category", value = e.Category }, new { title = "Time (UTC)", value = e.AtUtc.ToString("u", CultureInfo.InvariantCulture) } } },
                            new { type = "TextBlock", text = e.Summary, wrap = true },
                        },
                    },
                },
            },
        };
    }

    internal static string Verb(IntegrationEvent e) => e.Kind switch
    {
        IntegrationKind.AlertResolved => "Resolved",
        IntegrationKind.AlertEscalated => "ESCALATED",
        IntegrationKind.AlertRaised => "Alert",
        IntegrationKind.SecurityBlock => "Security",
        _ => "Operations",
    };
}

/// <summary>Splunk HTTP Event Collector.</summary>
public sealed class SplunkConnector(ConnectorOptions options, HttpClient http, ISecretStore secrets, TimeProvider time) : HttpConnector(options, http, secrets, time)
{
    public override async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        var token = Secret("token");
        if (string.IsNullOrEmpty(token))
        {
            return SendOutcome.Retry("The HEC token is not configured.");
        }

        var url = Options.Url.TrimEnd('/') + "/services/collector/event";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = Json(new { time = e.AtUtc.ToUnixTimeMilliseconds() / 1000.0, host = e.TerminalId, source = "atm360", sourcetype = Options.Setting("sourcetype", "atm360:ops"), index = Options.Setting("index") is { Length: > 0 } i ? i : null, @event = WebhookConnector.Payload(e) }),
        };
        req.Headers.TryAddWithoutValidation("Authorization", "Splunk " + token);
        var (outcome, res) = await PostAsync(req, ct);
        res?.Dispose();
        return outcome;
    }
}

/// <summary>
/// Azure Monitor Logs Ingestion API. The token is obtained with the client-credentials flow from the configured tenant and cached until shortly before it expires.
/// Needs a data collection endpoint, a rule id and a stream name in Settings (endpoint is Url, dcr, stream).
/// </summary>
public sealed class AzureMonitorConnector(ConnectorOptions options, HttpClient http, ISecretStore secrets, TimeProvider time) : HttpConnector(options, http, secrets, time)
{
    private string? _token;
    private DateTimeOffset _expires;

    public override async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        var token = await TokenAsync(ct);
        if (token.Outcome is not null)
        {
            return token.Outcome;
        }

        var url = $"{Options.Url.TrimEnd('/')}/dataCollectionRules/{Uri.EscapeDataString(Options.Setting("dcr"))}/streams/{Uri.EscapeDataString(Options.Setting("stream"))}?api-version=2023-01-01";
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(new[] { new { TimeGenerated = e.AtUtc, e.TerminalId, e.Region, e.Severity, e.Category, Kind = e.Kind.ToString(), e.Title, e.Summary, EventId = e.Id } }) };
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token.Value);
        var (outcome, res) = await PostAsync(req, ct);
        if (res?.StatusCode == HttpStatusCode.Unauthorized)
        {
            _token = null;   // refresh next time
            outcome = SendOutcome.Retry("HTTP 401");
        }

        res?.Dispose();
        return outcome;
    }

    private async Task<(string? Value, SendOutcome? Outcome)> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && Time.GetUtcNow() < _expires)
        {
            return (_token, null);
        }

        var id = Secret("clientId");
        var secret = Secret("clientSecret");
        var tenant = Options.Setting("tenant");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret) || tenant.Length == 0)
        {
            return (null, SendOutcome.Retry("Azure Monitor tenant, client id or client secret is not configured."));
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = id, ["client_secret"] = secret, ["scope"] = "https://monitor.azure.com//.default", ["grant_type"] = "client_credentials" }),
        };
        try
        {
            using var res = await Http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var c = Classify(res.StatusCode);
                return (null, c.Permanent ? SendOutcome.Fail("Token request refused: " + c.Error) : SendOutcome.Retry("Token request failed: " + c.Error));
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            _token = doc.RootElement.GetProperty("access_token").GetString();
            _expires = Time.GetUtcNow().AddSeconds(Math.Max(60, doc.RootElement.GetProperty("expires_in").GetInt32() - 120));
            return (_token, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException && !ct.IsCancellationRequested)
        {
            return (null, SendOutcome.Retry("Token request failed: " + ex.GetType().Name));
        }
    }
}

public interface ISyslogTransport
{
    Task SendAsync(string host, int port, bool tcp, byte[] message, CancellationToken ct);
}

public sealed class SocketSyslogTransport : ISyslogTransport
{
    public async Task SendAsync(string host, int port, bool tcp, byte[] message, CancellationToken ct)
    {
        if (tcp)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, ct);
            var framed = Encoding.ASCII.GetBytes(message.Length.ToString(CultureInfo.InvariantCulture) + " ").Concat(message).ToArray();   // RFC 6587 octet counting
            await client.GetStream().WriteAsync(framed, ct);
        }
        else
        {
            using var udp = new UdpClient();
            await udp.SendAsync(message, host, port, ct);
        }
    }
}

/// <summary>RFC 5424 syslog over UDP or TCP. Not encrypted: TLS syslog needs a certificate setup this change does not include, so send it only across a trusted management network.</summary>
public sealed class SyslogConnector(ConnectorOptions options, ISyslogTransport transport) : IConnector
{
    public string Name => options.Name;

    public string Type => options.Type;

    public async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        var port = int.TryParse(options.Setting("port", "514"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 514;
        var tcp = options.Setting("protocol", "udp").Equals("tcp", StringComparison.OrdinalIgnoreCase);
        try
        {
            await transport.SendAsync(options.Url, port, tcp, Encoding.UTF8.GetBytes(Format(e, options.Setting("hostname", Environment.MachineName))), ct);
            return SendOutcome.Success;
        }
        catch (Exception ex) when (ex is SocketException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SendOutcome.Retry(ex.GetType().Name);
        }
    }

    internal static string Format(IntegrationEvent e, string hostname)
    {
        var sev = e.Severity switch { "Critical" => 2, "Major" => 3, "Minor" => 4, "Warning" => 5, _ => 6 };
        var pri = 20 * 8 + sev;   // facility local4
        static string Esc(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
        static string Token(string s) => new([.. s.Where(c => c is > ' ' and < '\u007f')]);
        var sd = $"[atm360@32473 terminal=\"{Esc(e.TerminalId)}\" kind=\"{e.Kind}\" severity=\"{e.Severity}\" category=\"{Esc(e.Category)}\" id=\"{e.Id}\"]";
        var msg = e.Title.Replace('\n', ' ').Replace('\r', ' ');
        return $"<{pri}>1 {e.AtUtc:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} {Token(hostname)} ATM360 - {e.Kind} {sd} {msg}";
    }
}

public interface ISmtpSender
{
    Task SendAsync(string host, int port, bool ssl, string? user, string? password, MailMessage message, CancellationToken ct);
}

public sealed class SmtpClientSender : ISmtpSender
{
    public async Task SendAsync(string host, int port, bool ssl, string? user, string? password, MailMessage message, CancellationToken ct)
    {
        using var client = new SmtpClient(host, port) { EnableSsl = ssl, Timeout = 30_000 };
        if (!string.IsNullOrEmpty(user))
        {
            client.Credentials = new NetworkCredential(user, password);
        }

        await client.SendMailAsync(message, ct);
    }
}

public sealed class EmailConnector(ConnectorOptions options, ISmtpSender sender, ISecretStore secrets) : IConnector
{
    public string Name => options.Name;

    public string Type => options.Type;

    public async Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
    {
        try
        {
            using var m = new MailMessage { From = new MailAddress(options.Setting("from")), Subject = $"[ATM360] {TeamsConnector.Verb(e)}: {e.Title} - {e.TerminalId}", Body = Body(e) };
            foreach (var to in options.Setting("to").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                m.To.Add(new MailAddress(to));
            }

            if (m.To.Count == 0)
            {
                return SendOutcome.Fail("No recipient.");
            }

            m.Headers.Add("X-ATM360-Delivery", e.Id.ToString());
            var port = int.TryParse(options.Setting("port", "25"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 25;
            var user = options.SecretNames.TryGetValue("user", out var un) ? secrets.Get(un) : null;
            var pass = options.SecretNames.TryGetValue("password", out var pn) ? secrets.Get(pn) : null;
            await sender.SendAsync(options.Setting("host"), port, !options.Setting("ssl", "true").Equals("false", StringComparison.OrdinalIgnoreCase), user, pass, m, ct);
            return SendOutcome.Success;
        }
        catch (FormatException ex)
        {
            return SendOutcome.Fail("Bad address: " + ex.Message);
        }
        catch (SmtpFailedRecipientException ex)
        {
            return SendOutcome.Fail("Recipient refused: " + ex.Message);
        }
        catch (Exception ex) when (ex is SmtpException or IOException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SendOutcome.Retry(ex.GetType().Name);
        }
    }

    internal static string Body(IntegrationEvent e) =>
        $"{e.Title}\r\n\r\nATM: {e.TerminalId}\r\nRegion: {e.Region ?? "-"}\r\nSeverity: {e.Severity}\r\nCategory: {e.Category}\r\nTime (UTC): {e.AtUtc:u}\r\n\r\n{e.Summary}\r\n";
}
