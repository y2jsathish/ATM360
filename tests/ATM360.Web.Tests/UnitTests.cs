using System.Net;
using System.Security.Claims;
using System.Text;
using Atm360.Api.Contracts;
using Atm360.Web.Configuration;
using Atm360.Web.Services;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Auth;
using Atm360.Web.Services.Live;
using Atm360.Web.Tests.Support;

namespace Atm360.Web.Tests;

public class LiveGuardTests
{
    private static readonly DateTimeOffset Now = FakeApi.T0;

    private static EventDto Ev(Guid? id = null, DateTimeOffset? at = null) => new(id ?? Guid.NewGuid(), "T1", "D", "CardReader", "DN", "Service", "X", "Info", null, at ?? Now, 1, false, null, null);

    private static AtmStatusChangedDto St(DateTimeOffset at, string conn = "Connected") => new("T1", "North", "Unknown", conn, "Unknown", "InService", null, null, at);

    private static AlertDto Al(Guid id, DateTimeOffset last, string etag) => new(id, "T1", null, "T", "t", "Major", "Open", null, 1, last, last, null, null, null, null, null, etag);

    [Fact]
    public void Duplicate_event_is_rejected()
    {
        var g = new LiveGuard(new FakeTime(Now));
        var e = Ev();
        Assert.True(g.AcceptEvent(e));
        Assert.False(g.AcceptEvent(e));
    }

    [Fact]
    public void Event_with_implausible_future_timestamp_is_rejected()
    {
        var g = new LiveGuard(new FakeTime(Now));
        Assert.False(g.AcceptEvent(Ev(at: Now.AddHours(2))));
        Assert.True(g.AcceptEvent(Ev(at: Now.AddMinutes(4))));
        Assert.Equal(1, g.Rejected);
    }

    [Fact]
    public void Dedupe_memory_is_bounded()
    {
        var g = new LiveGuard(new FakeTime(Now), capacity: 3);
        var first = Ev();
        g.AcceptEvent(first);
        for (var i = 0; i < 3; i++) { g.AcceptEvent(Ev()); }
        Assert.True(g.AcceptEvent(first)); // aged out of the window, so accepted again: memory stays bounded
    }

    [Fact]
    public void Out_of_order_status_is_ignored_and_newer_is_accepted()
    {
        var g = new LiveGuard(new FakeTime(Now));
        Assert.True(g.AcceptStatus(St(Now.AddSeconds(-10), "Disconnected")));
        Assert.False(g.AcceptStatus(St(Now.AddSeconds(-20), "Connected"))); // older, arrived late
        Assert.False(g.AcceptStatus(St(Now.AddSeconds(-10), "Disconnected"))); // same instant, duplicate
        Assert.True(g.AcceptStatus(St(Now.AddSeconds(-5), "Connected")));
    }

    [Fact]
    public void Reset_after_reconnect_lets_reloaded_state_through()
    {
        var g = new LiveGuard(new FakeTime(Now));
        g.AcceptStatus(St(Now));
        g.ResetOrdering();
        Assert.True(g.AcceptStatus(St(Now.AddSeconds(-30))));
    }

    [Fact]
    public void Alert_duplicate_etag_and_stale_update_are_rejected()
    {
        var g = new LiveGuard(new FakeTime(Now));
        var id = Guid.NewGuid();
        Assert.True(g.AcceptAlert(Al(id, Now, "a")));
        Assert.False(g.AcceptAlert(Al(id, Now, "a")));
        Assert.False(g.AcceptAlert(Al(id, Now.AddMinutes(-1), "b")));
        Assert.True(g.AcceptAlert(Al(id, Now, "b"))); // state change at the same last-seen time (acknowledge) still passes
    }
}

public class BackoffTests
{
    [Fact]
    public void First_retry_is_immediate_then_doubles_to_the_cap_without_going_below_jitter_floor()
    {
        var cap = TimeSpan.FromSeconds(60);
        Assert.Equal(TimeSpan.Zero, ExponentialBackoffPolicy.DelayFor(0, cap, 0.5));
        Assert.Equal(2, ExponentialBackoffPolicy.DelayFor(1, cap, 0.5).TotalSeconds, 3);
        Assert.Equal(4, ExponentialBackoffPolicy.DelayFor(2, cap, 0.5).TotalSeconds, 3);
        Assert.Equal(8, ExponentialBackoffPolicy.DelayFor(3, cap, 0.5).TotalSeconds, 3);
        Assert.Equal(60, ExponentialBackoffPolicy.DelayFor(50, cap, 0.5).TotalSeconds, 3);
        Assert.InRange(ExponentialBackoffPolicy.DelayFor(50, cap, 0.0).TotalSeconds, 47.9, 48.1);
        Assert.InRange(ExponentialBackoffPolicy.DelayFor(50, cap, 1.0).TotalSeconds, 71.9, 72.1);
    }
}

public class OptionsTests
{
    private static PortalOptions Valid() => new() { Api = { BaseUrl = "https://x:5002/" }, Auth = { Mode = AuthMode.Entra, Entra = { Authority = "https://login.microsoftonline.com/t/v2.0", ClientId = "c", ApiScope = "api://a/.default" } } };

    [Fact]
    public void Valid_entra_configuration_has_no_errors() => Assert.Empty(Valid().Validate("Production"));

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void DevToken_is_refused_outside_Development(string env)
    {
        var o = Valid();
        o.Auth.Mode = AuthMode.DevToken;
        Assert.Contains(o.Validate(env), e => e.Contains("DevToken"));
    }

    [Fact]
    public void DevToken_is_allowed_in_Development()
    {
        var o = Valid();
        o.Auth.Mode = AuthMode.DevToken;
        Assert.Empty(o.Validate("Development"));
    }

    [Fact]
    public void Plain_http_api_url_and_missing_entra_settings_are_refused()
    {
        var o = new PortalOptions { Api = { BaseUrl = "http://x/" } };
        var errors = o.Validate("Production");
        Assert.Contains(errors, e => e.Contains("https"));
        Assert.Contains(errors, e => e.Contains("Entra"));
    }
}

public class AuthHelperTests
{
    [Theory]
    [InlineData("/fleet", "/fleet")]
    [InlineData("/atms/A1?x=1", "/atms/A1?x=1")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("", "/")]
    [InlineData(null, "/")]
    public void Return_url_must_be_local(string? input, string expected) => Assert.Equal(expected, AuthSetup.SafeLocal(input));

    [Fact]
    public void Session_cache_hides_tokens_behind_random_ids_and_forgets_on_remove()
    {
        var c = new ServerSessionCache(TimeProvider.System);
        var a = c.Put("tok-a", null);
        var b = c.Put("tok-b", null);
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("tok", a);
        Assert.True(c.TryGet(a, out var t, out _));
        Assert.Equal("tok-a", t);
        c.Remove(a);
        Assert.False(c.TryGet(a, out _, out _));
        Assert.False(c.TryGet("nope", out _, out _));
        Assert.False(c.TryGet(null, out _, out _));
    }

    [Fact]
    public void Role_rank_matches_the_api_model_and_unknown_roles_get_nothing()
    {
        Assert.Equal(4, PortalRoles.Rank("Administrator"));
        Assert.Equal(3, PortalRoles.Rank("Supervisor"));
        Assert.Equal(2, PortalRoles.Rank("Operator"));
        Assert.Equal(1, PortalRoles.Rank("Viewer"));
        Assert.Equal(1, PortalRoles.Rank("Auditor"));
        Assert.Equal(0, PortalRoles.Rank("Monitoring Operator"));
        var u = new ClaimsPrincipal(new ClaimsIdentity([new Claim("roles", "Viewer"), new Claim("roles", "Operator")], "t"));
        Assert.Equal(2, PortalRoles.BestRank(u));
        Assert.Equal(0, PortalRoles.BestRank(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [Fact]
    public void Unvalidated_jwt_reader_parses_roles_and_expiry_and_survives_garbage()
    {
        string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"{B64("{}")}.{B64("{\"preferred_username\":\"op1\",\"roles\":[\"Operator\",\"Viewer\"],\"exp\":4102444800}")}.sig";
        var claims = UnvalidatedJwt.ReadClaims(jwt);
        Assert.Equal(2, claims.Count(c => c.Type == "roles"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(4102444800), UnvalidatedJwt.Expiry(claims));
        Assert.Empty(UnvalidatedJwt.ReadClaims("not-a-jwt"));
        Assert.Empty(UnvalidatedJwt.ReadClaims("a.%%%.c"));
    }

    [Fact]
    public void Token_store_reports_expiry()
    {
        var s = new TokenStore();
        Assert.False(s.HasToken);
        s.Set("t", DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True(s.HasToken);
        s.Set("t", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.False(s.HasToken);
        Assert.True(s.Expired);
    }
}

public class CsvTests
{
    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("-5", "'-5")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    public void Cells_are_escaped_and_formula_safe(string input, string expected) => Assert.Equal(expected, CsvWriter.Cell(input));

    [Fact]
    public void Numbers_are_not_mangled_and_dates_are_utc_iso()
    {
        Assert.Equal("-5", CsvWriter.Cell(-5));
        Assert.Equal("2026-12-18T08:00:00Z", CsvWriter.Cell(FakeApi.T0));
        Assert.Equal(string.Empty, CsvWriter.Cell(null));
    }
}

public class DeviceClassTests
{
    [Theory]
    [InlineData("CardReader", "IDC")]
    [InlineData("CashDispenser", "CDM")]
    [InlineData("CashAcceptor", "CIM")]
    [InlineData("ReceiptPrinter", "PTR")]
    [InlineData("SIU", "SIU")]
    [InlineData("Weird", "?")]
    public void Xfs_codes(string cls, string xfs) => Assert.Equal(xfs, DeviceClassInfo.Xfs(cls));

    [Fact]
    public void Online_is_never_presented_as_no_alarm()
    {
        var now = FakeApi.T0;
        var stale = TimeSpan.FromMinutes(15);
        Assert.Contains("alarm Raised", DeviceClassInfo.Condition("Online", "Raised", now.AddSeconds(-5), now, stale));
        Assert.Contains("not reported", DeviceClassInfo.Condition("Online", "Unknown", now.AddSeconds(-5), now, stale));
        Assert.Contains("unknown", DeviceClassInfo.Condition("Online", "Clear", now.AddHours(-3), now, stale), StringComparison.OrdinalIgnoreCase);
    }
}

public class ApiClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(f(request));
        }
    }

    private static (Atm360ApiClient Client, Handler H, TokenStore Tokens) Make(Func<HttpRequestMessage, HttpResponseMessage> f, string? token = "tok")
    {
        var h = new Handler(f);
        var t = new TokenStore();
        t.Set(token, null);
        return (new Atm360ApiClient(new HttpClient(h) { BaseAddress = new Uri("https://api.test/") }, t, new FakeTime(FakeApi.T0)), h, t);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode s = HttpStatusCode.OK) => new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void Query_string_is_built_with_only_set_values_and_is_escaped()
    {
        var u = Atm360ApiClient.Url("api/v1/atms", ("region", "N&S"), ("vendor", null), ("search", " "), ("page", 2), ("from", FakeApi.T0));
        Assert.Equal("api/v1/atms?region=N%26S&page=2&from=2026-12-18T08%3A00%3A00.0000000Z", u);
    }

    [Fact]
    public async Task Bearer_token_is_sent_and_the_response_is_read()
    {
        var (c, h, _) = Make(_ => Json("""{"totalAtms":7,"byOperational":[],"byConnectivity":[],"byHealth":[],"byRegion":[],"byVendor":[],"openAlerts":1,"criticalOpenAlerts":0,"inMaintenance":0,"generatedUtc":"2026-12-18T08:00:00Z"}"""));
        var r = await c.GetFleetSummaryAsync(CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Equal(7, r.Value!.TotalAtms);
        Assert.Equal("Bearer tok", h.Seen[0].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Without_a_token_no_credential_is_invented()
    {
        var (c, h, _) = Make(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized), token: null);
        var r = await c.GetFleetSummaryAsync(CancellationToken.None);
        Assert.Null(h.Seen[0].Headers.Authorization);
        Assert.Equal(ApiFailure.Unauthorized, r.Failure);
    }

    [Fact]
    public async Task Expired_token_fails_locally_as_unauthorized_without_calling_the_api()
    {
        var (c, h, t) = Make(_ => Json("{}"));
        t.Set("old", FakeApi.T0.AddYears(-10));
        var r = await c.GetFleetSummaryAsync(CancellationToken.None);
        Assert.Equal(ApiFailure.Unauthorized, r.Failure);
        Assert.Empty(h.Seen);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ApiFailure.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, ApiFailure.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, ApiFailure.NotFound)]
    [InlineData(HttpStatusCode.PreconditionFailed, ApiFailure.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests, ApiFailure.RateLimited)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ApiFailure.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, ApiFailure.BadRequest)]
    public async Task Http_statuses_are_classified(HttpStatusCode status, ApiFailure expected)
    {
        var (c, _, _) = Make(_ => Json("""{"detail":"why"}""", status));
        var r = await c.GetAtmAsync("A1", CancellationToken.None);
        Assert.Equal(expected, r.Failure);
        if (expected == ApiFailure.BadRequest) { Assert.Equal("why", r.Detail); }
    }

    [Fact]
    public async Task Network_failure_is_unavailable_not_an_exception()
    {
        var h = new Handler(_ => throw new HttpRequestException("refused"));
        var c = new Atm360ApiClient(new HttpClient(h) { BaseAddress = new Uri("https://api.test/") }, new TokenStore(), new FakeTime(FakeApi.T0));
        var r = await c.GetFleetSummaryAsync(CancellationToken.None);
        Assert.Equal(ApiFailure.Unavailable, r.Failure);
    }

    [Fact]
    public async Task Cancelled_request_is_reported_as_cancelled()
    {
        var (c, _, _) = Make(_ => Json("{}"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var r = await c.GetFleetSummaryAsync(cts.Token);
        Assert.Equal(ApiFailure.Cancelled, r.Failure);
    }

    [Fact]
    public async Task Alert_action_sends_if_match_and_rejects_unknown_actions()
    {
        var (c, h, _) = Make(_ => Json("""{"alertId":"00000000-0000-0000-0000-000000000001","terminalId":"T","alertType":"x","title":"t","severity":"Major","state":"Acknowledged","occurrenceCount":1,"firstSeenUtc":"2026-12-18T08:00:00Z","lastSeenUtc":"2026-12-18T08:00:00Z","eTag":"e2"}"""));
        var id = Guid.NewGuid();
        var ok = await c.ChangeAlertAsync(id, "acknowledge", "\"e1\"", "seen", CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Equal("\"e1\"", h.Seen[0].Headers.GetValues("If-Match").Single());
        Assert.EndsWith($"/alerts/{id}/acknowledge", h.Seen[0].RequestUri!.AbsolutePath);
        var bad = await c.ChangeAlertAsync(id, "delete", null, null, CancellationToken.None);
        Assert.Equal(ApiFailure.BadRequest, bad.Failure);
        Assert.Single(h.Seen);
    }
}
