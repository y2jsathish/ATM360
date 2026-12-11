using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Atm360.Integrations;
using Atm360.RemoteOperations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atm360.Integrations.Tests;

internal sealed class Stub(Func<HttpRequestMessage, string, (HttpStatusCode, string, string?)> reply) : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string Body, HttpRequestMessage Req)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        Calls.Add((request.Method, request.RequestUri!.ToString(), body, request));
        var (code, text, location) = reply(request, body);
        var res = new HttpResponseMessage(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        if (location is not null)
        {
            res.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        }

        return res;
    }
}

internal sealed class Secrets(Dictionary<string, string> v) : ISecretStore
{
    public string? Get(string name) => v.GetValueOrDefault(name);
}

internal sealed class Clock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 11, 6, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan t) => _now += t;
}

public class IntegrationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 6, 0, 0, TimeSpan.Zero);

    private static IntegrationEvent Ev(IntegrationKind k = IntegrationKind.AlertRaised, string sev = "Major", string cat = "ServiceStopped", string term = "ATM001", string summary = "A service stopped.") =>
        IntegrationEvent.Create(k, T0, term, "North", sev, cat, "Service stopped", summary);

    private static ConnectorOptions Opt(string type, string url, params string[] hosts) => new() { Name = type + "1", Type = type, Url = url, AllowedHosts = [.. hosts], MinSeverity = "Info" };

    // ---- event hygiene

    [Fact]
    public void Event_text_is_scrubbed_and_clipped()
    {
        var e = IntegrationEvent.Create(IntegrationKind.AlertRaised, T0, "ATM1", null, "Major", "X", "t", "card 4111 1111 1111 1111 and password: hunter2 " + new string('x', 5000));
        Assert.DoesNotContain("4111", e.Summary);
        Assert.DoesNotContain("hunter2", e.Summary);
        Assert.True(e.Summary.Length <= 1000);
        Assert.Equal("Warning", IntegrationEvent.Create(IntegrationKind.AlertRaised, T0, "A", null, "bogus", "X", "t", "s").Severity);
    }

    // ---- options and endpoint policy

    [Theory]
    [InlineData("https://hooks.example.com/x", true)]
    [InlineData("http://hooks.example.com/x", false)]
    [InlineData("https://evil.example.org/x", false)]
    [InlineData("https://user:pw@hooks.example.com/x", false)]
    [InlineData("not a url", false)]
    public void Only_https_to_allowed_hosts(string url, bool ok) => Assert.Equal(ok, EndpointPolicy.TryCheck(url, ["hooks.example.com"], out _));

    [Fact]
    public void Wildcard_hosts_match_subdomains_but_not_the_bare_domain_or_lookalikes()
    {
        string[] allow = ["*.webhook.office.com"];
        Assert.True(EndpointPolicy.HostAllowed("a.webhook.office.com", allow));
        Assert.False(EndpointPolicy.HostAllowed("webhook.office.com", allow));
        Assert.False(EndpointPolicy.HostAllowed("evilwebhook.office.com.attacker.net", allow));
        Assert.False(EndpointPolicy.HostAllowed("xwebhook.office.com", allow));
    }

    [Fact]
    public void Options_validation_reports_each_problem()
    {
        Assert.Empty(new IntegrationOptions { Enabled = false, Connectors = [new() { Type = "nope" }] }.Validate());
        var bad = new IntegrationOptions
        {
            Enabled = true,
            Connectors =
            [
                new() { Name = "a", Type = "Teams", Url = "https://x.example.com", AllowedHosts = [] },
                new() { Name = "a", Type = "Webhook", Url = "http://x.example.com", AllowedHosts = ["x.example.com"] },
                new() { Name = "b", Type = "Carrier pigeon" },
                new() { Name = "c", Type = "ServiceNow", Url = "https://x.service-now.com", AllowedHosts = ["x.service-now.com"] },
                new() { Name = "d", Type = "Email" },
                new() { Name = "e", Type = "Syslog", Url = "siem.internal", AllowedHosts = ["other"] },
            ],
        };
        Assert.True(bad.Validate().Count >= 7, string.Join("|", bad.Validate()));
        var good = new IntegrationOptions
        {
            Enabled = true,
            Connectors =
            [
                new() { Name = "teams", Type = "Teams", Url = "https://x.webhook.office.com/y", AllowedHosts = ["*.webhook.office.com"] },
                new() { Name = "snow", Type = "ServiceNow", Url = "https://x.service-now.com", AllowedHosts = ["x.service-now.com"], SecretNames = { ["token"] = "snow-token" } },
                new() { Name = "sys", Type = "Syslog", Url = "siem.internal", AllowedHosts = ["siem.internal"] },
                new() { Name = "mail", Type = "Email", Settings = { ["host"] = "smtp", ["from"] = "a@b.c", ["to"] = "d@e.f" } },
            ],
        };
        Assert.Empty(good.Validate());
    }

    [Fact]
    public void Severity_and_kind_filters()
    {
        var c = new ConnectorOptions { MinSeverity = "Major", Kinds = [IntegrationKind.AlertRaised] };
        Assert.True(c.Wants(Ev(sev: "Critical")));
        Assert.False(c.Wants(Ev(sev: "Minor")));
        Assert.False(c.Wants(Ev(IntegrationKind.AlertResolved, "Critical")));
    }

    // ---- http connectors

    [Fact]
    public async Task Webhook_signs_the_body_and_never_follows_a_wrong_host()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, "{}", null));
        var o = Opt("Webhook", "https://hooks.example.com/in", "hooks.example.com");
        o.SecretNames["key"] = "k";
        var c = new WebhookConnector(o, new HttpClient(stub), new Secrets(new() { ["k"] = "s3cret" }), new Clock());
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        var call = stub.Calls.Single();
        Assert.True(call.Req.Headers.Contains("X-ATM360-Signature"));
        Assert.Contains("\"terminalId\":\"ATM001\"", call.Body);

        var wrong = new WebhookConnector(Opt("Webhook", "https://other.example.net/in", "hooks.example.com"), new HttpClient(stub), new Secrets([]), new Clock());
        var r = await wrong.SendAsync(Ev(), default);
        Assert.True(r.Permanent);
        Assert.Single(stub.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true, false)]
    [InlineData(HttpStatusCode.InternalServerError, false, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false, false)]
    [InlineData(HttpStatusCode.BadRequest, false, true)]
    [InlineData(HttpStatusCode.Unauthorized, false, true)]
    [InlineData(HttpStatusCode.Redirect, false, true)]
    public void Status_codes_map_to_retry_or_give_up(HttpStatusCode code, bool ok, bool permanent)
    {
        var r = HttpConnector.Classify(code);
        Assert.Equal(ok, r.Ok);
        Assert.Equal(permanent, r.Permanent);
    }

    [Fact]
    public async Task Teams_posts_an_adaptive_card()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, "1", null));
        var c = new TeamsConnector(Opt("Teams", "https://x.webhook.office.com/y", "*.webhook.office.com"), new HttpClient(stub), new Secrets([]), new Clock());
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        using var doc = JsonDocument.Parse(stub.Calls.Single().Body);
        Assert.Equal("application/vnd.microsoft.card.adaptive", doc.RootElement.GetProperty("attachments")[0].GetProperty("contentType").GetString());
        Assert.Contains("ATM001", stub.Calls.Single().Body);
    }

    [Fact]
    public async Task Splunk_uses_the_hec_token_and_waits_when_it_is_missing()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.OK, "{}", null));
        var o = Opt("Splunk", "https://splunk.example.com:8088", "splunk.example.com");
        o.SecretNames["token"] = "hec";
        var missing = await new SplunkConnector(o, new HttpClient(stub), new Secrets([]), new Clock()).SendAsync(Ev(), default);
        Assert.False(missing.Ok);
        Assert.False(missing.Permanent);
        Assert.Empty(stub.Calls);
        var ok = await new SplunkConnector(o, new HttpClient(stub), new Secrets(new() { ["hec"] = "tok" }), new Clock()).SendAsync(Ev(), default);
        Assert.True(ok.Ok);
        Assert.Equal("Splunk tok", stub.Calls.Single().Req.Headers.GetValues("Authorization").Single());
        Assert.EndsWith("/services/collector/event", stub.Calls.Single().Url);
    }

    [Fact]
    public async Task Azure_monitor_fetches_a_token_once_and_reuses_it()
    {
        var stub = new Stub((r, _) => r.RequestUri!.Host == "login.microsoftonline.com"
            ? (HttpStatusCode.OK, "{\"access_token\":\"AT\",\"expires_in\":3600}", null)
            : (HttpStatusCode.NoContent, string.Empty, null));
        var o = Opt("AzureMonitor", "https://dce.eastus.ingest.monitor.azure.com", "*.ingest.monitor.azure.com");
        o.SecretNames["clientId"] = "id";
        o.SecretNames["clientSecret"] = "sec";
        o.Settings["tenant"] = "t1";
        o.Settings["dcr"] = "dcr-1";
        o.Settings["stream"] = "Custom-Atm360_CL";
        var c = new AzureMonitorConnector(o, new HttpClient(stub), new Secrets(new() { ["id"] = "a", ["sec"] = "b" }), new Clock());
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        Assert.Single(stub.Calls, x => x.Url.Contains("login.microsoftonline.com"));
        var post = stub.Calls.Last();
        Assert.Contains("/dataCollectionRules/dcr-1/streams/Custom-Atm360_CL?api-version=", post.Url);
        Assert.Equal("Bearer AT", post.Req.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task Azure_monitor_refused_token_request_is_not_retried_forever()
    {
        var stub = new Stub((_, _) => (HttpStatusCode.Unauthorized, "{}", null));
        var o = Opt("AzureMonitor", "https://d.ingest.monitor.azure.com", "*.ingest.monitor.azure.com");
        o.SecretNames["clientId"] = "id";
        o.SecretNames["clientSecret"] = "sec";
        o.Settings["tenant"] = "t1";
        var r = await new AzureMonitorConnector(o, new HttpClient(stub), new Secrets(new() { ["id"] = "a", ["sec"] = "b" }), new Clock()).SendAsync(Ev(), default);
        Assert.True(r.Permanent);
    }

    // ---- syslog and email

    [Fact]
    public void Syslog_follows_rfc5424_and_escapes_structured_data()
    {
        var e = IntegrationEvent.Create(IntegrationKind.AlertRaised, T0, "AT\"M]1", "R", "Critical", "Cat", "line1\nline2", "s");
        var m = SyslogConnector.Format(e, "host name");
        Assert.StartsWith("<162>1 2026-12-11T06:00:00.000Z hostname ATM360 - AlertRaised [atm360@32473 ", m);
        Assert.Contains("terminal=\"AT\\\"M\\]1\"", m);
        Assert.DoesNotContain('\n', m);
    }

    private sealed class Tx : ISyslogTransport
    {
        public List<(string Host, int Port, bool Tcp, string Text)> Sent { get; } = [];

        public bool Fail { get; set; }

        public Task SendAsync(string host, int port, bool tcp, byte[] message, CancellationToken ct)
        {
            if (Fail)
            {
                throw new System.Net.Sockets.SocketException();
            }

            Sent.Add((host, port, tcp, Encoding.UTF8.GetString(message)));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Syslog_sends_and_retries_on_socket_errors()
    {
        var tx = new Tx();
        var o = Opt("Syslog", "siem.internal", "siem.internal");
        o.Settings["protocol"] = "tcp";
        o.Settings["port"] = "6514";
        var c = new SyslogConnector(o, tx);
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        Assert.Equal(("siem.internal", 6514, true), (tx.Sent[0].Host, tx.Sent[0].Port, tx.Sent[0].Tcp));
        tx.Fail = true;
        var r = await c.SendAsync(Ev(), default);
        Assert.False(r.Ok);
        Assert.False(r.Permanent);
    }

    private sealed class Mail : ISmtpSender
    {
        public List<MailMessage> Sent { get; } = [];

        public Task SendAsync(string host, int port, bool ssl, string? user, string? password, MailMessage message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Email_sends_to_every_recipient_and_a_bad_address_is_permanent()
    {
        var mail = new Mail();
        var o = new ConnectorOptions { Name = "m", Type = "Email", Settings = { ["host"] = "smtp", ["from"] = "atm360@bank.example", ["to"] = "a@bank.example; b@bank.example" } };
        Assert.True((await new EmailConnector(o, mail, new Secrets([])).SendAsync(Ev(), default)).Ok);
        Assert.Equal(2, mail.Sent.Single().To.Count);
        o.Settings["to"] = "not-an-address";
        Assert.True((await new EmailConnector(o, mail, new Secrets([])).SendAsync(Ev(), default)).Permanent);
    }

    // ---- ticketing

    private static (TicketingConnector C, Stub S, InMemoryTicketMap Map) Snow(bool existing = false)
    {
        var n = 0;
        var stub = new Stub((r, _) =>
        {
            if (r.Method == HttpMethod.Get)
            {
                return (HttpStatusCode.OK, existing ? "{\"result\":[{\"sys_id\":\"OLD1\"}]}" : "{\"result\":[]}", null);
            }

            return r.Method == HttpMethod.Post ? (HttpStatusCode.Created, $"{{\"result\":{{\"sys_id\":\"INC{++n}\"}}}}", null) : (HttpStatusCode.OK, "{}", null);
        });
        var o = Opt("ServiceNow", "https://bank.service-now.com", "bank.service-now.com");
        o.SecretNames["token"] = "t";
        var map = new InMemoryTicketMap();
        var sys = new ServiceNowSystem(o, new HttpClient(stub), new Secrets(new() { ["t"] = "tok" }));
        return (new TicketingConnector(sys, map, new RootCauseAdvisor(CommandCatalogue.Default)), stub, map);
    }

    [Fact]
    public async Task Ticket_lifecycle_one_ticket_per_terminal_and_category()
    {
        var (c, s, map) = Snow();
        Assert.True((await c.SendAsync(Ev(), default)).Ok);                                          // lookup + create
        Assert.True((await c.SendAsync(Ev(), default)).Ok);                                          // same key: a note, not a new ticket
        Assert.True((await c.SendAsync(Ev(IntegrationKind.AlertEscalated, "Critical"), default)).Ok); // note + priority
        Assert.True((await c.SendAsync(Ev(term: "ATM002"), default)).Ok);                            // another ATM: another ticket
        Assert.Equal(2, s.Calls.Count(x => x.Method == HttpMethod.Post));
        var patches = s.Calls.Where(x => x.Method == HttpMethod.Patch).ToList();
        Assert.Equal(2, patches.Count);
        Assert.Contains("\"urgency\":\"1\"", patches[1].Body);
        Assert.Contains("Suggested read-only diagnostics", s.Calls.First(x => x.Method == HttpMethod.Post).Body);

        Assert.True((await c.SendAsync(Ev(IntegrationKind.AlertResolved), default)).Ok);
        Assert.Contains("\"state\":\"6\"", s.Calls.Last().Body);
        Assert.Equal(1, map.Count);   // ATM002 is still open
        Assert.True((await c.SendAsync(Ev(IntegrationKind.AlertResolved), default)).Ok);   // already closed: nothing to do
        Assert.Equal(1, s.Calls.Count(x => x.Body.Contains("\"state\":\"6\"")));
    }

    [Fact]
    public async Task An_existing_open_incident_is_reused_after_the_map_was_lost()
    {
        var (c, s, _) = Snow(existing: true);
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        Assert.DoesNotContain(s.Calls, x => x.Method == HttpMethod.Post);
        Assert.Contains("correlation_id", s.Calls[0].Url);
    }

    [Fact]
    public async Task A_failed_create_leaves_no_ticket_in_the_map_so_the_retry_creates_it()
    {
        var fail = true;
        var stub = new Stub((r, _) => r.Method == HttpMethod.Get ? (HttpStatusCode.OK, "{\"result\":[]}", null) : fail ? (HttpStatusCode.ServiceUnavailable, "{}", null) : (HttpStatusCode.Created, "{\"result\":{\"sys_id\":\"X\"}}", null));
        var o = Opt("ServiceNow", "https://bank.service-now.com", "bank.service-now.com");
        o.SecretNames["token"] = "t";
        var map = new InMemoryTicketMap();
        var c = new TicketingConnector(new ServiceNowSystem(o, new HttpClient(stub), new Secrets(new() { ["t"] = "x" })), map, new RootCauseAdvisor(CommandCatalogue.Default));
        Assert.False((await c.SendAsync(Ev(), default)).Ok);
        Assert.Equal(0, map.Count);
        fail = false;
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        Assert.Equal(1, map.Count);
    }

    [Fact]
    public async Task Two_ticket_systems_do_not_share_ticket_references()
    {
        var map = new InMemoryTicketMap();
        string Run(string name)
        {
            var stub = new Stub((r, _) => r.Method == HttpMethod.Get ? (HttpStatusCode.OK, "{\"result\":[]}", null) : (HttpStatusCode.Created, $"{{\"result\":{{\"sys_id\":\"{name}-1\"}}}}", null));
            var o = Opt("ServiceNow", "https://bank.service-now.com", "bank.service-now.com");
            o.Name = name;
            o.SecretNames["token"] = "t";
            var c = new TicketingConnector(new ServiceNowSystem(o, new HttpClient(stub), new Secrets(new() { ["t"] = "x" })), map, new RootCauseAdvisor(CommandCatalogue.Default));
            c.SendAsync(Ev(), default).GetAwaiter().GetResult();
            return name;
        }

        Run("a");
        Run("b");
        Assert.Equal(2, map.Count);
    }

    [Fact]
    public async Task Remedy_logs_in_creates_and_resolves()
    {
        var stub = new Stub((r, _) =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/jwt/login", StringComparison.Ordinal))
            {
                return (HttpStatusCode.OK, "JWTTOKEN", null);
            }

            return r.Method == HttpMethod.Post ? (HttpStatusCode.Created, string.Empty, "https://remedy.bank.example/api/arsys/v1/entry/HPD:IncidentInterface_Create/INC000001|INC000001") : (HttpStatusCode.NoContent, string.Empty, null);
        });
        var o = Opt("Remedy", "https://remedy.bank.example", "remedy.bank.example");
        o.SecretNames["user"] = "u";
        o.SecretNames["password"] = "p";
        var map = new InMemoryTicketMap();
        var c = new TicketingConnector(new RemedySystem(o, new HttpClient(stub), new Secrets(new() { ["u"] = "svc", ["p"] = "pw" }), new Clock()), map, new RootCauseAdvisor(CommandCatalogue.Default));
        Assert.True((await c.SendAsync(Ev(), default)).Ok);
        Assert.Equal("AR-JWT JWTTOKEN", stub.Calls.Last().Req.Headers.GetValues("Authorization").Single());
        Assert.Equal(1, map.Count);
        Assert.True((await c.SendAsync(Ev(IntegrationKind.AlertResolved), default)).Ok);
        Assert.Equal(HttpMethod.Put, stub.Calls.Last().Method);
        Assert.Equal(0, map.Count);
        Assert.Equal(1, stub.Calls.Count(x => x.Url.EndsWith("/api/jwt/login", StringComparison.Ordinal)));
    }

    [Fact]
    public void Root_cause_hints_only_name_read_only_catalogue_commands()
    {
        var a = new RootCauseAdvisor(CommandCatalogue.Default);
        foreach (var cat in new[] { "ServiceStopped", "NetworkDown", "SelfHealingEscalated", "VynamicViewDown", "Unknown" })
        {
            var text = a.Advise(cat);
            Assert.DoesNotContain("restart", text.Replace("before any restart", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("services.list", a.Advise("ServiceStopped"));
    }

    // ---- dispatcher

    private sealed class Fake(string name, Queue<SendOutcome> script) : IConnector
    {
        public string Name => name;

        public string Type => "Fake";

        public List<IntegrationEvent> Got { get; } = [];

        public Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct)
        {
            Got.Add(e);
            return Task.FromResult(script.Count > 0 ? script.Dequeue() : SendOutcome.Success);
        }
    }

    private static IntegrationDispatcher Dispatcher(IntegrationOptions o, params (IConnector, ConnectorOptions)[] c) =>
        new(o, c, new Clock(), NullLogger<IntegrationDispatcher>.Instance, () => 0);

    private static IntegrationOptions Fast() => new() { Enabled = true, QueueCapacity = 10, MaxAttempts = 3, BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(2) };

    [Fact]
    public async Task Dispatcher_retries_temporary_failures_then_succeeds()
    {
        var f = new Fake("f", new([SendOutcome.Retry("503"), SendOutcome.Retry("503")]));
        var d = Dispatcher(Fast(), (f, new ConnectorOptions { Name = "f", MinSeverity = "Info" }));
        d.Publish(Ev());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await DrainWithRealTimeAsync(d, cts.Token);
        Assert.Equal(3, f.Got.Count);
        Assert.Equal(1, d.Status().Single().Sent);
        Assert.Empty(d.DeadLetters);
    }

    [Fact]
    public async Task Dispatcher_dead_letters_permanent_failures_and_exhausted_retries_and_moves_on()
    {
        var f = new Fake("f", new([SendOutcome.Fail("400"), SendOutcome.Retry("a"), SendOutcome.Retry("b"), SendOutcome.Retry("c")]));
        var d = Dispatcher(Fast(), (f, new ConnectorOptions { Name = "f", MinSeverity = "Info" }));
        var e1 = Ev();
        var e2 = Ev(term: "ATM002");
        var e3 = Ev(term: "ATM003");
        d.Publish(e1);
        d.Publish(e2);
        d.Publish(e3);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await DrainWithRealTimeAsync(d, cts.Token);
        Assert.Equal(2, d.DeadLetters.Count);
        Assert.Equal(e3.Id, f.Got[^1].Id);
        Assert.Equal(1, d.Status().Single().Sent);
    }

    [Fact]
    public async Task Same_event_id_is_delivered_once_and_filters_apply_per_connector()
    {
        var all = new Fake("all", []);
        var major = new Fake("major", []);
        var d = Dispatcher(Fast(), (all, new ConnectorOptions { Name = "all", MinSeverity = "Info" }), (major, new ConnectorOptions { Name = "major", MinSeverity = "Major" }));
        var e = Ev(sev: "Minor");
        d.Publish(e);
        d.Publish(e);
        d.Publish(Ev(sev: "Critical", term: "ATM9"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await DrainWithRealTimeAsync(d, cts.Token);
        Assert.Equal(2, all.Got.Count);
        Assert.Single(major.Got);
    }

    [Fact]
    public void A_full_queue_drops_the_oldest_and_counts_it()
    {
        var f = new Fake("f", []);
        var o = Fast();
        o.QueueCapacity = 10;
        var d = Dispatcher(o, (f, new ConnectorOptions { Name = "f", MinSeverity = "Info" }));
        for (var i = 0; i < 15; i++)
        {
            d.Publish(Ev(term: "ATM" + i));
        }

        var s = d.Status().Single();
        Assert.Equal(10, s.Queued);
        Assert.Equal(5, s.Dropped);
    }

    [Fact]
    public async Task A_connector_that_throws_is_treated_as_a_temporary_failure()
    {
        var d = Dispatcher(Fast(), (new Thrower(), new ConnectorOptions { Name = "t", MinSeverity = "Info" }));
        d.Publish(Ev());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await DrainWithRealTimeAsync(d, cts.Token);
        Assert.Single(d.DeadLetters);
    }

    private sealed class Thrower : IConnector
    {
        public string Name => "t";

        public string Type => "Fake";

        public Task<SendOutcome> SendAsync(IntegrationEvent e, CancellationToken ct) => throw new InvalidOperationException("bug");
    }

    private static Task DrainWithRealTimeAsync(IntegrationDispatcher d, CancellationToken ct) => d.DrainAsync(ct);
}
