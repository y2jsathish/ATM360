using System.Net;
using System.Text;
using Atm360.Api.Contracts;
using Atm360.Web.Components.Pages;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Auth;
using Atm360.Web.Services.Live;
using Atm360.Web.Tests.Support;
using Bunit;
using Xunit;

namespace Atm360.Web.Tests;

public class MonitoringGuardTests
{
    private static readonly DateTimeOffset Now = FakeApi.T0;

    [Fact]
    public void An_older_or_repeated_heartbeat_is_dropped_and_a_newer_one_is_shown()
    {
        var g = new LiveGuard(new FakeTime(Now));
        Assert.True(g.AcceptHeartbeat(new("T1", "N", Now, 1)));
        Assert.False(g.AcceptHeartbeat(new("T1", "N", Now, 1)));
        Assert.False(g.AcceptHeartbeat(new("T1", "N", Now.AddSeconds(-5), 0)));
        Assert.True(g.AcceptHeartbeat(new("T1", "N", Now.AddSeconds(30), 2)));
        Assert.True(g.AcceptHeartbeat(new("T2", "N", Now, 1)));   // ordering is per terminal
    }

    [Fact]
    public void A_heartbeat_from_the_future_is_rejected() => Assert.False(new LiveGuard(new FakeTime(Now)).AcceptHeartbeat(new("T1", "N", Now.AddHours(3), 1)));

    [Fact]
    public void Health_pushes_are_ordered_by_the_scorers_calculation_time()
    {
        var g = new LiveGuard(new FakeTime(Now));
        Assert.True(g.AcceptHealth(new("T1", "N", 80, "Degraded", "Healthy", "1.0", Now)));
        Assert.False(g.AcceptHealth(new("T1", "N", 95, "Healthy", "Degraded", "1.0", Now.AddSeconds(-1))));
        Assert.True(g.AcceptHealth(new("T1", "N", 95, "Healthy", "Degraded", "1.0", Now.AddSeconds(1))));
    }

    [Fact]
    public void After_a_reconnect_the_ordering_memory_is_cleared_so_the_authoritative_reload_is_not_rejected()
    {
        var g = new LiveGuard(new FakeTime(Now));
        Assert.True(g.AcceptHeartbeat(new("T1", "N", Now, 1)));
        g.ResetOrdering();
        Assert.True(g.AcceptHeartbeat(new("T1", "N", Now, 1)));
    }
}

public class MonitoringApiClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request);
            return Task.FromResult(f(request));
        }
    }

    private static (Atm360ApiClient Client, Handler H) Make(Func<HttpRequestMessage, HttpResponseMessage> f)
    {
        var h = new Handler(f);
        var t = new TokenStore();
        t.Set("tok", null);
        return (new Atm360ApiClient(new HttpClient(h) { BaseAddress = new Uri("https://api.test/") }, t, new FakeTime(FakeApi.T0)), h);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode s = HttpStatusCode.OK) => new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Atm_list_sends_sort_direction_and_activity_only_when_asked()
    {
        var (c, h) = Make(_ => Json("""{"items":[],"total":0,"page":1,"pageSize":50}"""));
        await c.ListAtmsAsync(new AtmQuery(Sort: "health", Dir: "desc", IncludeActivity: true), CancellationToken.None);
        await c.ListAtmsAsync(new AtmQuery(), CancellationToken.None);
        Assert.Contains("sort=health", h.Seen[0].RequestUri!.Query);
        Assert.Contains("dir=desc", h.Seen[0].RequestUri!.Query);
        Assert.Contains("include=activity", h.Seen[0].RequestUri!.Query);
        Assert.DoesNotContain("sort=", h.Seen[1].RequestUri!.Query);
        Assert.DoesNotContain("include=", h.Seen[1].RequestUri!.Query);
    }

    [Fact]
    public async Task Atm_summary_without_the_new_fields_still_parses_as_null_not_zero()
    {
        var (c, _) = Make(_ => Json("""{"items":[{"terminalId":"T1","vendor":"NCR","model":"M","branch":null,"city":null,"region":"R","siteCriticality":"Standard","connectivity":"Connected","operational":"InService","statusSinceUtc":"2026-12-18T08:00:00Z","inMaintenance":false,"healthScore":null,"healthState":null,"lastSeenUtc":null,"bufferedEventCount":null}],"total":1,"page":1,"pageSize":50}"""));
        var r = await c.ListAtmsAsync(new AtmQuery(), CancellationToken.None);
        var a = Assert.Single(r.Value!.Items);
        Assert.Null(a.ActiveAlerts);
        Assert.Null(a.LastEventUtc);
    }

    [Fact]
    public async Task Devices_events_and_quarantine_call_the_new_routes_with_their_filters()
    {
        var (c, h) = Make(r => r.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal)
            ? Json("""{"items":[],"nextCursor":null}""")
            : r.RequestUri.AbsolutePath.EndsWith("/quarantine", StringComparison.Ordinal)
                ? Json("""{"items":[],"total":0,"page":1,"pageSize":50,"reasonCounts":[]}""")
                : Json("""{"items":[],"total":0,"page":1,"pageSize":50}"""));
        await c.ListDevicesAsync(new DeviceQuery(DeviceClass: "CashDispenser", Alarm: "Raised", Sort: "alarm", Dir: "desc"), CancellationToken.None);
        await c.ListFleetEventsAsync(new FleetEventQuery(Terminal: "T1", Origin: "live", Cursor: "abc"), CancellationToken.None);
        await c.ListQuarantineAsync(new QuarantineQuery(Reason: "UnknownDevice"), CancellationToken.None);
        Assert.Equal("/api/v1/devices", h.Seen[0].RequestUri!.AbsolutePath);
        Assert.Contains("deviceClass=CashDispenser", h.Seen[0].RequestUri!.Query);
        Assert.Contains("alarm=Raised", h.Seen[0].RequestUri!.Query);
        Assert.Equal("/api/v1/events", h.Seen[1].RequestUri!.AbsolutePath);
        Assert.Contains("origin=live", h.Seen[1].RequestUri!.Query);
        Assert.Contains("cursor=abc", h.Seen[1].RequestUri!.Query);
        Assert.Equal("/api/v1/ingest/quarantine", h.Seen[2].RequestUri!.AbsolutePath);
        Assert.Contains("reason=UnknownDevice", h.Seen[2].RequestUri!.Query);
    }

    [Fact]
    public async Task A_503_from_quarantine_is_reported_as_unavailable_not_as_an_empty_list()
    {
        var (c, _) = Make(_ => Json("""{"detail":"x"}""", HttpStatusCode.ServiceUnavailable));
        var r = await c.ListQuarantineAsync(new QuarantineQuery(), CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal(ApiFailure.Unavailable, r.Failure);
    }
}

public class DevicesPageTests : PortalTestBase
{
    [Fact]
    public void All_five_devices_show_state_and_alarm_as_separate_columns()
    {
        var page = RenderPage<Devices>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-CDM", page.Markup));
        foreach (var d in new[] { "DN200V-IDC", "DN200V-CIM", "DN200V-PTR", "DN200V-SIU" })
        {
            Assert.Contains(d, page.Markup);
        }

        Assert.Contains("5 devices match", page.Markup);
        Assert.Contains("12", page.Markup);   // raw XFS code of the CDM row is passed through
        var chips = page.FindAll("span.mud-chip-content").Select(c => c.TextContent.Trim()).ToList();
        Assert.Equal(5, chips.Count(c => c == "Online"));
        Assert.Equal(1, chips.Count(c => c == "Raised"));   // Online and alarm raised are both shown for the CDM
    }

    [Fact]
    public void Clicking_a_column_header_asks_the_server_to_sort_and_flips_the_direction()
    {
        var page = RenderPage<Devices>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-CDM", page.Markup));
        page.Find("button[aria-label='Sort by Alarm']").Click();
        page.WaitForAssertion(() => Assert.Equal(("alarm", "asc"), (Api.LastDeviceQuery!.Sort, Api.LastDeviceQuery.Dir)));
        page.Find("button[aria-label='Sort by Alarm']").Click();
        page.WaitForAssertion(() => Assert.Equal("desc", Api.LastDeviceQuery!.Dir));
    }

    [Fact]
    public void A_device_that_never_reported_state_says_so_instead_of_showing_ok()
    {
        Api.Devices = [Api.Devices[0] with { State = null, Alarm = null, ObservedUtc = null }];
        var page = RenderPage<Devices>();
        page.WaitForAssertion(() => Assert.Contains("Not reported", page.Markup));
        Assert.Contains("never", page.Markup);
    }
}

public class FleetSortAndLiveTests : PortalTestBase
{
    [Fact]
    public void Header_sort_goes_to_the_server_across_the_whole_result()
    {
        var page = RenderPage<Fleet>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        page.Find("button[aria-label='Sort by Health']").Click();
        page.WaitForAssertion(() => Assert.Equal(("health", "asc"), (Api.LastAtmQuery!.Sort, Api.LastAtmQuery.Dir)));
        Assert.Equal(1, Api.LastAtmQuery!.Page);
    }

    [Fact]
    public void A_pushed_health_change_updates_the_row_without_a_reload()
    {
        var page = RenderPage<Fleet>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        var before = Api.Calls;
        Live.RaiseHealth(new("DN200V-LAB01", "North", 42, "Critical", "Healthy", "1.0", FakeApi.T0.AddMinutes(1)));
        page.WaitForAssertion(() => Assert.Contains("42", page.Markup));
        Assert.Equal(before, Api.Calls);
    }

    [Fact]
    public void A_pushed_heartbeat_moves_the_last_heartbeat_time_of_the_visible_row()
    {
        var page = RenderPage<Fleet>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        var stamp = FakeApi.T0.AddMinutes(10);
        Live.RaiseHeartbeat(new("DN200V-LAB01", "North", stamp, 9));
        page.WaitForAssertion(() => Assert.Contains(stamp.ToLocalTime().ToString("MM-dd HH:mm:ss"), page.Markup));
    }
}

public class FleetEventsPageTests : PortalTestBase
{
    private static EventDto Ev(string terminal, bool replayed) => new(Guid.NewGuid(), terminal, "DN200V-CDM", "CashDispenser", "DieboldNixdorf", "Service", replayed ? "OldFault" : "NewFault", "Major", "Online", FakeApi.T0, 1, replayed, null, null);

    [Fact]
    public void Events_load_for_the_whole_fleet_without_choosing_a_terminal_and_replay_is_marked()
    {
        Api.FleetEvents = [Ev("DN200V-LAB01", false), Ev("NCR-0002", true)];
        var page = RenderPage<Events>();
        page.WaitForAssertion(() => Assert.Contains("NCR-0002", page.Markup));
        Assert.Contains("DN200V-LAB01", page.Markup);
        Assert.Contains("Replay", page.Markup);
        Assert.Null(Api.LastEventQuery!.Terminal);
        Assert.Equal("all", Api.LastEventQuery.Origin);
    }

    [Fact]
    public void A_live_push_is_added_to_the_open_window_once()
    {
        var page = RenderPage<Events>();
        page.WaitForAssertion(() => Assert.Contains("loaded from", page.Markup));
        var e = Ev("DN200V-LAB01", false);
        Live.RaiseEvents([e]);
        page.WaitForAssertion(() => Assert.Contains("NewFault", page.Markup));
        Live.RaiseEvents([e]);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page.Markup, "NewFault"));
    }
}

public class QuarantinePageTests : PortalTestBase
{
    [Fact]
    public void Rows_show_reason_and_detail_and_the_page_says_it_is_read_only()
    {
        Api.Quarantine = [new(1, "DN200V-LAB01", Guid.NewGuid(), "UnknownDevice", "Device DN200V-X is not registered", FakeApi.T0, 512, "Quarantined")];
        var page = RenderPage<Quarantine>();
        page.WaitForAssertion(() => Assert.Contains("UnknownDevice", page.Markup));
        Assert.Contains("not registered", page.Markup);
        Assert.Contains("Read-only", page.Markup);
        Assert.Contains("never replayed", page.Markup.Replace("Nothing here is replayed, released or deleted", "never replayed"));
    }

    [Fact]
    public void A_permission_failure_is_shown_as_a_failure_not_as_an_empty_quarantine()
    {
        Api.QuarantineFailure = ApiFailure.Unavailable;
        var page = RenderPage<Quarantine>();
        page.WaitForAssertion(() => Assert.Contains("evt.QuarantinedEvents", page.Markup));
        Assert.DoesNotContain("No quarantined events match", page.Markup);
        Assert.Contains("not an empty quarantine", page.Markup);
    }
}

public class AnalyticsPageTests : PortalTestBase
{
    private static FleetTrendDto Trend() => new(FakeApi.T0.AddHours(-3), FakeApi.T0, "hour", 3,
        [new(FakeApi.T0.AddHours(-3), 3, 0, 0, 0, 0), new(FakeApi.T0.AddHours(-2), 2, 1, 0, 0, 0), new(FakeApi.T0.AddHours(-1), 1, 1, 1, 0, 0)], "Rebuilt from history.");

    [Fact]
    public void Trends_come_from_the_api_and_the_latest_sample_is_stated_in_words()
    {
        Api.Trend = Trend();
        Api.Fault = new(FakeApi.T0.AddDays(-2), FakeApi.T0, "day", 5, [new(FakeApi.T0.AddDays(-2), 2, [new("Major", 2)]), new(FakeApi.T0.AddDays(-1), 3, [new("Minor", 3)])], [new("CashLow", 4)], "Counted by first-seen time.");
        var page = RenderPage<Atm360.Web.Components.Pages.Analytics>();
        page.WaitForAssertion(() => Assert.Contains("1 connected, 1 silent, 1 disconnected", page.Markup));
        Assert.Contains("5 alerts in the period", page.Markup);
        Assert.Contains("CashLow (4)", page.Markup);
    }

    [Fact]
    public void An_api_without_trends_says_not_available_instead_of_drawing_anything()
    {
        var page = RenderPage<Atm360.Web.Components.Pages.Analytics>();
        page.WaitForAssertion(() => Assert.Contains("The API did not return a trend", page.Markup));
        Assert.Contains("The API did not return a fault trend", page.Markup);
    }

    [Fact]
    public void Overview_prefers_the_servers_severity_counts_over_the_sample()
    {
        Api.Summary = Api.Summary with { AlertsBySeverity = [new("Critical", 7), new("Major", 3)] };
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("all open alerts", page.Markup));
        Assert.DoesNotContain("latest 0", page.Markup);
    }
}

public class OlderApiTests : PortalTestBase
{
    [Fact]
    public void Devices_page_tells_the_operator_the_api_is_older_than_the_portal_when_the_route_is_missing()
    {
        Api.FailAll = ApiFailure.NotFound;
        var page = RenderPage<Devices>();
        page.WaitForAssertion(() => Assert.Contains("probably older than the portal", page.Markup));
        Assert.DoesNotContain("No devices match", page.Markup);
    }
}
