using System.Net;
using System.Net.Mail;
using Atm360.Alerting;
using Atm360.Alerting.Engine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Tests;

internal sealed class FakeSmtp : ISmtpTransport
{
    public List<(string Subject, string Body, string[] To, string? Delivery)> Sent { get; } = [];

    public Exception? Throw { get; set; }

    public Task SendAsync(MailMessage m, CancellationToken ct)
    {
        if (Throw is not null)
        {
            throw Throw;
        }

        Sent.Add((m.Subject, m.Body, [.. m.To.Select(a => a.Address)], m.Headers["X-ATM360-Delivery"]));
        return Task.CompletedTask;
    }
}

internal sealed class FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        Calls.Add((request, body));
        return respond(request, body);
    }
}

internal sealed class Secrets(params (string, string)[] kv) : ISecretProvider
{
    public string? Get(string name) => kv.FirstOrDefault(k => k.Item1 == name).Item2;
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public class SenderTests
{
    private static NotificationPayload P() => new("Raised", 0, Guid.NewGuid(), "ATM1", "Dubai", "CashLow", "Cash is running low", "Major", "Open", 1, F.Now, F.Now, null);

    private static ChannelDef Email(string target = "ops@example.com; noc@example.com") => new(1, "ops", "Email", target, null, 4, null, true, true, true);

    private static ChannelDef Hook(string? secret = "hook", string target = "https://siem.example.com/atm360") => new(2, "siem", "Webhook", target, secret, 4, null, true, true, true);

    private static IOptions<AlertingOptions> Opts(string host = "smtp.example.com", string from = "atm360@example.com") =>
        Options.Create(new AlertingOptions { Smtp = new SmtpOptions { Host = host, From = from } });

    [Fact]
    public async Task Email_goes_to_every_recipient_with_a_subject_body_and_delivery_id()
    {
        var smtp = new FakeSmtp();
        var r = await new EmailSender(smtp, Opts()).SendAsync(Email(), P(), 42, default);
        Assert.True(r.Ok);
        var m = Assert.Single(smtp.Sent);
        Assert.Equal(["ops@example.com", "noc@example.com"], m.To);
        Assert.Equal("[ATM360] Major: Cash is running low - ATM1", m.Subject);
        Assert.Contains("ATM1 (Dubai)", m.Body);
        Assert.Equal("42", m.Delivery);
    }

    [Fact]
    public async Task Email_failures_are_classified_as_retry_or_final()
    {
        var smtp = new FakeSmtp();
        var sender = new EmailSender(smtp, Opts());
        smtp.Throw = new SmtpException("server busy");
        Assert.Equal((false, false), Pair(await sender.SendAsync(Email(), P(), 1, default)));
        smtp.Throw = new IOException("connection reset");
        Assert.Equal((false, false), Pair(await sender.SendAsync(Email(), P(), 1, default)));
        smtp.Throw = new SmtpFailedRecipientException("mailbox unavailable");
        Assert.Equal((false, true), Pair(await sender.SendAsync(Email(), P(), 1, default)));
        Assert.Equal((false, true), Pair(await sender.SendAsync(Email("not an address"), P(), 1, default)));
        Assert.Equal((false, true), Pair(await sender.SendAsync(Email(" ; "), P(), 1, default)));
        Assert.Equal((false, false), Pair(await new EmailSender(smtp, Opts(host: "")).SendAsync(Email(), P(), 1, default)));   // not configured yet: keep the message
    }

    private static (bool Ok, bool Permanent) Pair(SendOutcome o) => (o.Ok, o.Permanent);

    [Fact]
    public async Task A_webhook_carries_a_signature_the_receiver_can_verify()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        var clock = new ManualClock(new DateTimeOffset(F.Now));
        var r = await new WebhookSender(new HttpClient(handler), new Secrets(("hook", "s3cret")), clock).SendAsync(Hook(), P(), 7, default);
        Assert.True(r.Ok);
        var (req, body) = Assert.Single(handler.Calls);
        var ts = req.Headers.GetValues("X-ATM360-Timestamp").Single();
        Assert.Equal(new DateTimeOffset(F.Now).ToUnixTimeSeconds().ToString(), ts);
        Assert.Equal("sha256=" + WebhookSender.Sign("s3cret", ts, body), req.Headers.GetValues("X-ATM360-Signature").Single());
        Assert.NotEqual(WebhookSender.Sign("other", ts, body), WebhookSender.Sign("s3cret", ts, body));
        Assert.Equal("7", req.Headers.GetValues("X-ATM360-Delivery").Single());
        Assert.Equal("application/json", req.Content!.Headers.ContentType!.MediaType);
        Assert.Equal(P().Kind, PayloadCodec.Deserialize(body)!.Kind);
    }

    [Theory]
    [InlineData(500, false, false)]
    [InlineData(503, false, false)]
    [InlineData(429, false, false)]
    [InlineData(408, false, false)]
    [InlineData(400, false, true)]
    [InlineData(401, false, true)]
    [InlineData(404, false, true)]
    [InlineData(302, false, true)]
    [InlineData(204, true, false)]
    public async Task Webhook_status_codes_decide_between_done_retry_and_give_up(int status, bool ok, bool permanent)
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage((HttpStatusCode)status));
        var r = await new WebhookSender(new HttpClient(handler), new Secrets(("hook", "x")), TimeProvider.System).SendAsync(Hook(), P(), 1, default);
        Assert.Equal((ok, permanent), Pair(r));
    }

    [Fact]
    public async Task A_missing_secret_is_retried_a_network_error_is_retried_and_a_non_https_target_is_refused()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        var sender = new WebhookSender(new HttpClient(handler), new Secrets(), TimeProvider.System);
        var noSecret = await sender.SendAsync(Hook(), P(), 1, default);
        Assert.Equal((false, false), Pair(noSecret));
        Assert.Contains("hook", noSecret.Error);
        Assert.Empty(handler.Calls);   // nothing unsigned is ever sent to a channel that is meant to be signed

        var down = new WebhookSender(new HttpClient(new FakeHandler((_, _) => throw new HttpRequestException("no route"))), new Secrets(("hook", "x")), TimeProvider.System);
        Assert.Equal((false, false), Pair(await down.SendAsync(Hook(), P(), 1, default)));
        Assert.Equal((false, true), Pair(await sender.SendAsync(Hook(target: "http://siem.example.com/x"), P(), 1, default)));
        Assert.Equal((false, true), Pair(await sender.SendAsync(Hook(target: "not a url"), P(), 1, default)));
    }

    [Fact]
    public async Task A_channel_without_a_secret_name_is_sent_unsigned()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        var r = await new WebhookSender(new HttpClient(handler), new Secrets(), TimeProvider.System).SendAsync(Hook(secret: null), P(), 1, default);
        Assert.True(r.Ok);
        Assert.False(handler.Calls[0].Request.Headers.Contains("X-ATM360-Signature"));
    }

    [Fact]
    public void Secrets_come_from_configuration_not_from_the_database()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Alerting:Secrets:hook"] = "v" }).Build();
        var p = new ConfigurationSecretProvider(cfg);
        Assert.Equal("v", p.Get("hook"));
        Assert.Null(p.Get("other"));
    }
}

public class OptionsTests
{
    [Fact]
    public void Disabled_options_need_nothing_and_defaults_are_valid_when_enabled()
    {
        Assert.Empty(new AlertingOptions { PollInterval = TimeSpan.Zero }.Validate());
        Assert.Empty(new AlertingOptions { Enabled = true }.Validate());
    }

    [Fact]
    public void Each_bad_value_is_reported()
    {
        var o = new AlertingOptions { Enabled = true, PollInterval = TimeSpan.Zero, SweepInterval = TimeSpan.Zero, SilentSweepInterval = TimeSpan.Zero, CacheRefresh = TimeSpan.Zero, SettleDelay = TimeSpan.FromSeconds(-1), BatchSize = 0, MassSilenceFraction = 0 };
        o.Dispatch.MaxAttempts = 0;
        o.Dispatch.Parallelism = 99;
        Assert.Equal(9, o.Validate().Count);
    }

    [Fact]
    public void Registration_does_nothing_when_disabled_and_refuses_a_missing_worker_connection_when_enabled()
    {
        var off = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Assert.False(off.AddAtm360Alerting<NullAlertChangeSink>(new ConfigurationBuilder().Build()));
        Assert.Empty(off);

        var on = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Alerting:Enabled"] = "true" }).Build();
        Assert.Contains("ConnectionStrings:Worker", Assert.Throws<InvalidOperationException>(() => on.AddAtm360Alerting<NullAlertChangeSink>(cfg)).Message);

        var ok = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var good = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Alerting:Enabled"] = "true", ["ConnectionStrings:Worker"] = "Server=x;Database=y" }).Build();
        Assert.True(ok.AddAtm360Alerting<NullAlertChangeSink>(good));
        Assert.True(ok.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)) >= 2);
    }
}
