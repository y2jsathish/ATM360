using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Engine;

public sealed record SendOutcome(bool Ok, bool Permanent, string? Error)
{
    public static SendOutcome Success { get; } = new(true, false, null);

    public static SendOutcome Retry(string error) => new(false, false, error);

    public static SendOutcome Fail(string error) => new(false, true, error);
}

public interface INotificationSender
{
    string ChannelType { get; }

    Task<SendOutcome> SendAsync(ChannelDef channel, NotificationPayload payload, long notificationId, CancellationToken ct);
}

/// <summary>Where signing secrets come from: configuration backed by environment variables or a vault, never the database.</summary>
public interface ISecretProvider
{
    string? Get(string name);
}

public sealed class ConfigurationSecretProvider(IConfiguration configuration) : ISecretProvider
{
    public string? Get(string name) => configuration[$"Alerting:Secrets:{name}"];
}

/// <summary>Seam over the SMTP client so tests can capture messages.</summary>
public interface ISmtpTransport
{
    Task SendAsync(MailMessage message, CancellationToken ct);
}

public sealed class SmtpTransport(IOptions<AlertingOptions> options) : ISmtpTransport
{
    public async Task SendAsync(MailMessage message, CancellationToken ct)
    {
        var o = options.Value.Smtp;
        using var client = new SmtpClient(o.Host, o.Port) { EnableSsl = o.UseSsl, Timeout = 30_000 };
        if (!string.IsNullOrEmpty(o.UserName))
        {
            client.Credentials = new NetworkCredential(o.UserName, o.Password);
        }

        await client.SendMailAsync(message, ct);
    }
}

public sealed class EmailSender(ISmtpTransport transport, IOptions<AlertingOptions> options) : INotificationSender
{
    public string ChannelType => "Email";

    public async Task<SendOutcome> SendAsync(ChannelDef channel, NotificationPayload payload, long notificationId, CancellationToken ct)
    {
        var o = options.Value.Smtp;
        if (string.IsNullOrWhiteSpace(o.Host) || string.IsNullOrWhiteSpace(o.From))
        {
            return SendOutcome.Retry("SMTP is not configured (Alerting:Smtp:Host and From).");
        }

        try
        {
            using var message = new MailMessage { From = new MailAddress(o.From), Subject = PayloadCodec.Subject(payload), Body = PayloadCodec.Body(payload), IsBodyHtml = false };
            var any = false;
            foreach (var to in channel.Target.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                message.To.Add(new MailAddress(to));
                any = true;
            }

            if (!any)
            {
                return SendOutcome.Fail("The channel has no recipient address.");
            }

            message.Headers.Add("X-ATM360-Delivery", notificationId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await transport.SendAsync(message, ct);
            return SendOutcome.Success;
        }
        catch (FormatException ex)
        {
            return SendOutcome.Fail($"Bad address: {ex.Message}");   // retrying a malformed address cannot help
        }
        catch (SmtpFailedRecipientException ex)
        {
            return SendOutcome.Fail($"Recipient refused: {ex.Message}");
        }
        catch (Exception ex) when (ex is SmtpException or IOException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SendOutcome.Retry(ex.Message);
        }
    }
}

/// <summary>
/// POSTs the payload as JSON with an HMAC-SHA256 signature over "timestamp.body", so the receiver can reject forged or replayed calls, and a delivery
/// id header so it can ignore a repeat. Redirects are not followed.
/// </summary>
public sealed class WebhookSender(HttpClient http, ISecretProvider secrets, TimeProvider time) : INotificationSender
{
    public string ChannelType => "Webhook";

    public async Task<SendOutcome> SendAsync(ChannelDef channel, NotificationPayload payload, long notificationId, CancellationToken ct)
    {
        if (!Uri.TryCreate(channel.Target, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return SendOutcome.Fail("The webhook address is not an https URL.");
        }

        var body = PayloadCodec.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var ts = time.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        req.Headers.Add("X-ATM360-Delivery", notificationId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Headers.Add("X-ATM360-Timestamp", ts);
        if (channel.SecretName is { } name)
        {
            var secret = secrets.Get(name);
            if (string.IsNullOrEmpty(secret))
            {
                return SendOutcome.Retry($"The signing secret '{name}' is not configured.");
            }

            req.Headers.Add("X-ATM360-Signature", "sha256=" + Sign(secret, ts, body));
        }

        try
        {
            using var res = await http.SendAsync(req, ct);
            var code = (int)res.StatusCode;
            if (res.IsSuccessStatusCode)
            {
                return SendOutcome.Success;
            }

            var why = $"HTTP {code}";
            return RetryPolicy.IsPermanent(code) || code is >= 300 and < 400 ? SendOutcome.Fail(why) : SendOutcome.Retry(why);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SendOutcome.Retry(ex.Message);
        }
    }

    internal static string Sign(string secret, string timestamp, string body) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body))).ToLowerInvariant();
}
