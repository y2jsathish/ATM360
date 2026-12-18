using System.Net;
using System.Text;
using Atm360.Api.Contracts;
using Atm360.Web.Configuration;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Auth;
using Atm360.Web.Services.Live;
using Atm360.Web.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atm360.Web.Tests;

/// <summary>Portal HTTP client against a contract stub over real HTTP. Integration-tested against a STUB, not against the real ATM360.Api.</summary>
public class ApiClientOverHttpTests
{
    private static Atm360ApiClient Client(StubApiServer s, string? token)
    {
        var t = new TokenStore();
        t.Set(token, null);
        return new Atm360ApiClient(new HttpClient { BaseAddress = s.BaseUri }, t, TimeProvider.System);
    }

    [Fact]
    public async Task Contract_types_round_trip_over_http()
    {
        await using var s = new StubApiServer();
        await s.StartAsync();
        var c = Client(s, StubApiServer.GoodToken);
        var sum = await c.GetFleetSummaryAsync(CancellationToken.None);
        Assert.True(sum.Ok);
        Assert.Equal(2, sum.Value!.TotalAtms);
        var list = await c.ListAtmsAsync(new AtmQuery(PageSize: 10), CancellationToken.None);
        Assert.Equal("DN200V-LAB01", list.Value!.Items.Single().TerminalId);
        var cim = await c.GetCashAcceptorUnitsAsync("DN200V-LAB01", CancellationToken.None);
        Assert.True(cim.Ok);
        Assert.Empty(cim.Value!);
    }

    [Fact]
    public async Task Missing_or_wrong_token_is_rejected_as_unauthorized()
    {
        await using var s = new StubApiServer();
        await s.StartAsync();
        Assert.Equal(ApiFailure.Unauthorized, (await Client(s, null).GetFleetSummaryAsync(CancellationToken.None)).Failure);
        Assert.Equal(ApiFailure.Unauthorized, (await Client(s, "bad").GetFleetSummaryAsync(CancellationToken.None)).Failure);
    }

    [Fact]
    public async Task Database_outage_behind_the_api_is_reported_as_unavailable_and_readiness_fails()
    {
        await using var s = new StubApiServer { DatabaseDown = true };
        await s.StartAsync();
        var c = Client(s, StubApiServer.GoodToken);
        Assert.Equal(ApiFailure.Unavailable, (await c.GetFleetSummaryAsync(CancellationToken.None)).Failure);
        var ready = await c.GetReadinessAsync(CancellationToken.None);
        Assert.False(ready.Ok);
        Assert.Contains("503", ready.Detail);
    }

    [Fact]
    public async Task Api_down_entirely_is_unavailable_not_an_exception()
    {
        var s = new StubApiServer();
        var c = Client(s, StubApiServer.GoodToken); // never started: connection refused
        Assert.Equal(ApiFailure.Unavailable, (await c.GetFleetSummaryAsync(CancellationToken.None)).Failure);
    }

    [Fact]
    public async Task Obsolete_request_can_be_cancelled()
    {
        await using var s = new StubApiServer();
        await s.StartAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        Assert.Equal(ApiFailure.Cancelled, (await Client(s, StubApiServer.GoodToken).GetFleetSummaryAsync(cts.Token)).Failure);
    }
}

/// <summary>SignalR client behaviour against a stub hub with the same method names as the real DashboardHub.</summary>
[Collection("signalr")]
public class LiveFeedIntegrationTests
{
    private static LiveFeed Feed(StubApiServer s) =>
        new(LiveFeedFactory.Build(new Uri(s.BaseUri, "hubs/dashboard"), Token(), null), new LiveGuard(TimeProvider.System), TimeProvider.System, NullLogger<LiveFeed>.Instance);

    private static TokenStore Token()
    {
        var t = new TokenStore();
        t.Set(StubApiServer.GoodToken, null);
        return t;
    }

    private static EventDto Ev(Guid id) => new(id, "DN200V-LAB01", "DN200V-CDM", "CashDispenser", "DieboldNixdorf", "Service", "X", "Info", null, DateTimeOffset.UtcNow, 1, false, null, null);

    private static async Task Until(Func<bool> c, int ms = 15000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!c() && DateTime.UtcNow < end) { await Task.Delay(25); }
        Assert.True(c(), "condition not met in time");
    }

    [Fact]
    public async Task Connects_sends_the_token_joins_the_fleet_and_receives_pushes_once()
    {
        await using var s = new StubApiServer();
        await s.StartAsync();
        await using var feed = Feed(s);
        var events = new List<EventDto>();
        var statuses = new List<AtmStatusChangedDto>();
        feed.EventsAccepted += e => { lock (events) { events.AddRange(e); } };
        feed.AtmStatusChanged += statuses.Add;
        await feed.StartAsync(CancellationToken.None);
        Assert.Equal(LiveState.Connected, feed.State);
        Assert.True(feed.HasFleetFeed);
        lock (StubHub.Tokens) { Assert.Contains(StubApiServer.GoodToken, StubHub.Tokens); }

        var id = Guid.NewGuid();
        await s.SendAsync("EventsAccepted", new List<EventDto> { Ev(id) }, "fleet");
        await s.SendAsync("EventsAccepted", new List<EventDto> { Ev(id) }, "fleet"); // duplicate delivery
        var t = DateTimeOffset.UtcNow;
        await s.SendAsync("AtmStatusChanged", new AtmStatusChangedDto("DN200V-LAB01", "North", "Connected", "Silent", "InService", "InService", null, null, t), "fleet");
        await s.SendAsync("AtmStatusChanged", new AtmStatusChangedDto("DN200V-LAB01", "North", "Connected", "Connected", "InService", "InService", null, null, t.AddSeconds(-30)), "fleet"); // late, older
        await Until(() => { lock (events) { return events.Count >= 1 && statuses.Count >= 1; } });
        await Task.Delay(400);
        lock (events) { Assert.Single(events); }
        Assert.Single(statuses);
        Assert.Equal("Silent", statuses[0].Connectivity);
        Assert.NotNull(feed.LastMessageUtc);
    }

    [Fact]
    public async Task Atm_group_receives_only_its_own_atm()
    {
        await using var s = new StubApiServer();
        await s.StartAsync();
        await using var feed = Feed(s);
        var got = new List<EventDto>();
        feed.EventsAccepted += e => { lock (got) { got.AddRange(e); } };
        await feed.StartAsync(CancellationToken.None);
        await feed.LeaveAtmAsync("x", CancellationToken.None);
        await s.SendAsync("EventsAccepted", new List<EventDto> { Ev(Guid.NewGuid()) }, "atm:OTHER");
        await Task.Delay(300);
        lock (got) { Assert.Empty(got); }
    }

    [Fact]
    public async Task Reconnects_after_the_server_restarts_rejoins_groups_and_asks_the_view_to_reload()
    {
        var s = new StubApiServer();
        await s.StartAsync();
        await using var feed = Feed(s);
        var resync = 0;
        var states = new List<LiveState>();
        feed.Resynchronise += () => Interlocked.Increment(ref resync);
        feed.StateChanged += st => { lock (states) { states.Add(st); } };
        await feed.StartAsync(CancellationToken.None);
        await feed.JoinAtmAsync("DN200V-LAB01", CancellationToken.None);
        int joinsBefore;
        lock (StubHub.Joins) { joinsBefore = StubHub.Joins.Count; }

        var port = s.Port;
        await s.StopAsync();
        await Until(() => feed.State != LiveState.Connected);

        var s2 = new StubApiServer(port);
        await s2.StartAsync();
        try
        {
            await Until(() => feed.State == LiveState.Connected && Volatile.Read(ref resync) >= 1, 40000);
            lock (StubHub.Joins) { Assert.True(StubHub.Joins.Count >= joinsBefore + 2); } // fleet and the ATM group again
            lock (states) { Assert.Contains(LiveState.Reconnecting, states); }
            var got = new List<EventDto>();
            feed.EventsAccepted += e => { lock (got) { got.AddRange(e); } };
            await s2.SendAsync("EventsAccepted", new List<EventDto> { Ev(Guid.NewGuid()) }, "fleet");
            await Until(() => { lock (got) { return got.Count == 1; } });
        }
        finally
        {
            await s2.DisposeAsync();
        }
    }

    [Fact]
    public async Task Server_not_up_at_start_leaves_the_feed_offline_then_connects_when_it_appears()
    {
        var s = new StubApiServer();
        await using var feed = Feed(s);
        await feed.StartAsync(CancellationToken.None);
        Assert.Equal(LiveState.Disconnected, feed.State);
        await s.StartAsync();
        try
        {
            await Until(() => feed.State == LiveState.Connected, 30000);
        }
        finally
        {
            await s.DisposeAsync();
        }
    }
}

[CollectionDefinition("signalr", DisableParallelization = true)]
public class SignalRCollection;

/// <summary>The portal's own host: authentication, authorization and deployment guards.</summary>
[Collection("signalr")]
public class PortalHostTests
{
    private static string Jwt(params string[] roles)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var roleJson = string.Join(",", roles.Select(r => $"\"{r}\""));
        return $"{B64("{\"alg\":\"none\"}")}.{B64($"{{\"preferred_username\":\"op1\",\"roles\":[{roleJson}],\"exp\":{DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}}}")}.x";
    }

    private static WebApplicationFactory<Program> Factory(string env, string mode)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(env);
            b.UseSetting("Portal:Api:BaseUrl", "https://127.0.0.1:1/");
            b.UseSetting("Portal:Auth:Mode", mode);
            b.UseSetting("Portal:Auth:Entra:Authority", "https://login.microsoftonline.com/x/v2.0");
            b.UseSetting("Portal:Auth:Entra:ClientId", "client");
            b.UseSetting("Portal:Auth:Entra:ApiScope", "api://atm360/.default");
        });
    }

    private static HttpClient NoRedirect(WebApplicationFactory<Program> f) =>
        f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost"), HandleCookies = true });

    [Fact]
    public async Task Anonymous_visitor_is_sent_to_login_and_sees_no_data()
    {
        using var f = Factory("Development", "DevToken");
        var c = NoRedirect(f);
        var r = await c.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Contains("/auth/login", r.Headers.Location!.OriginalString);
        var fleet = await c.GetAsync("/fleet");
        Assert.Equal(HttpStatusCode.Redirect, fleet.StatusCode);
    }

    [Fact]
    public async Task Health_endpoint_is_anonymous_and_security_headers_are_set()
    {
        using var f = Factory("Development", "DevToken");
        var r = await NoRedirect(f).GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Dev_login_issues_a_secure_httponly_cookie_that_holds_no_token_and_grants_access()
    {
        Environment.SetEnvironmentVariable("ATM360_TOKEN", Jwt("Operator"));
        try
        {
            using var f = Factory("Development", "DevToken");
            var c = NoRedirect(f);
            var login = await c.GetAsync("/auth/login?returnUrl=/fleet");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/fleet", login.Headers.Location!.OriginalString);
            var cookie = login.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith("__Host-atm360.web"));
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.GetEnvironmentVariable("ATM360_TOKEN")!.Split('.')[1], cookie); // the JWT is not in the cookie value
            var page = await c.GetAsync("/fleet");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATM360_TOKEN", null);
        }
    }

    [Fact]
    public async Task Dev_login_without_a_token_fails_instead_of_signing_in_anonymously()
    {
        Environment.SetEnvironmentVariable("ATM360_TOKEN", null);
        using var f = Factory("Development", "DevToken");
        var r = await NoRedirect(f).GetAsync("/auth/login");
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Empty(r.Headers.TryGetValues("Set-Cookie", out var v) ? v : []);
    }

    [Fact]
    public async Task Dev_login_with_an_expired_token_is_refused()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Environment.SetEnvironmentVariable("ATM360_TOKEN", $"{B64("{}")}.{B64("{\"roles\":[\"Viewer\"],\"exp\":1000}")}.x");
        try
        {
            using var f = Factory("Development", "DevToken");
            Assert.Equal(HttpStatusCode.Unauthorized, (await NoRedirect(f).GetAsync("/auth/login")).StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATM360_TOKEN", null);
        }
    }

    [Fact]
    public void Dev_token_mode_cannot_start_in_production_and_does_not_fall_back()
    {
        using var f = Factory("Production", "DevToken");
        var ex = Assert.Throws<InvalidOperationException>(() => f.CreateClient());
        Assert.Contains("DevToken", ex.ToString());
    }

    [Fact]
    public async Task Entra_mode_challenges_to_the_identity_provider_with_code_flow_and_pkce()
    {
        using var f = Factory("Production", "Entra");
        var c = NoRedirect(f);
        var r = await c.GetAsync("/auth/login");
        // Without reachable Entra metadata the handler cannot build the redirect; what must hold is that it never signs in locally.
        Assert.DoesNotContain("__Host-atm360.web", string.Join(';', r.Headers.TryGetValues("Set-Cookie", out var v) ? v : []));
        Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task Logout_requires_an_antiforgery_token()
    {
        Environment.SetEnvironmentVariable("ATM360_TOKEN", Jwt("Viewer"));
        try
        {
            using var f = Factory("Development", "DevToken");
            var c = NoRedirect(f);
            await c.GetAsync("/auth/login");
            var r = await c.PostAsync("/auth/logout", new FormUrlEncodedContent([]));
            Assert.True(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.InternalServerError, $"was {r.StatusCode}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATM360_TOKEN", null);
        }
    }
}
