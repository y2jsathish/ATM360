using System.Net;
using Atm360.Api.Contracts;
using Atm360.Api.Endpoints;
using Atm360.Api.Live;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Atm360.Api.Tests;

/// <summary>Pure rules: run everywhere, no database.</summary>
public class QueryRulesTests
{
    [Fact]
    public void Sort_defaults_and_accepts_allowed_fields_in_any_case()
    {
        Assert.True(QueryRules.TryParseSort(null, null, ReadEndpoints.AtmSorts, "terminal", out var f, out var d, out _));
        Assert.Equal(("terminal", false), (f, d));
        Assert.True(QueryRules.TryParseSort("HEALTH", "DESC", ReadEndpoints.AtmSorts, "terminal", out f, out d, out _));
        Assert.Equal(("health", true), (f, d));
    }

    [Theory]
    [InlineData("terminalId; DROP TABLE", null)]
    [InlineData("unknown", "asc")]
    [InlineData("terminal", "sideways")]
    public void Sort_rejects_unknown_fields_and_directions(string sort, string? dir)
    {
        Assert.False(QueryRules.TryParseSort(sort, dir, ReadEndpoints.AtmSorts, "terminal", out _, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Fleet_cursor_round_trips_and_carries_the_atm_id()
    {
        var at = new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);
        var c = QueryRules.EncodeFleetCursor(at, 42, 9001);
        Assert.True(QueryRules.TryDecodeFleetCursor(c, out var a, out var atm, out var seq));
        Assert.Equal((at, 42, 9001L), (a, atm, seq));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-base64!!")]
    [InlineData("MTox")]
    public void Fleet_cursor_rejects_garbage_and_the_per_atm_cursor_format(string cursor) =>
        Assert.False(QueryRules.TryDecodeFleetCursor(cursor, out _, out _, out _));

    [Fact]
    public void Per_atm_cursors_are_not_accepted_as_fleet_cursors() =>
        Assert.False(QueryRules.TryDecodeFleetCursor(Mapping_Encode(), out _, out _, out _));

    private static string Mapping_Encode() =>
        Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{DateTime.UtcNow.Ticks}:5")).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("all", null, true)]
    [InlineData("live", false, true)]
    [InlineData("Replayed", true, true)]
    [InlineData("history", null, false)]
    public void Origin_filter_parses(string? text, bool? expected, bool ok)
    {
        Assert.Equal(ok, QueryRules.TryParseOrigin(text, out var replayed));
        if (ok)
        {
            Assert.Equal(expected, replayed);
        }
    }

    [Fact]
    public void Severity_name_is_null_when_there_is_no_alert() => Assert.Null(QueryRules.SeverityName(null));
}

public class HubNotifierTests
{
    private sealed class Capture : IHubDelivery
    {
        public List<(IReadOnlyList<string> Groups, string Method, object Payload)> Sent { get; } = [];

        public Task SendAsync(IReadOnlyList<string> groups, string method, object payload, CancellationToken ct)
        {
            Sent.Add((groups, method, payload));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Heartbeat_and_health_go_to_exactly_the_groups_that_status_changes_use()
    {
        var cap = new Capture();
        IDashboardNotifier n = new HubDashboardNotifier(cap);
        var now = DateTimeOffset.UtcNow;
        await n.HeartbeatSeenAsync("T1", "Dubai", 1, new HeartbeatSeenDto("T1", "Dubai", now, 7), default);
        await n.HealthChangedAsync("T1", "Dubai", 1, new HealthChangedDto("T1", "Dubai", 80, "Degraded", "Healthy", "1.0", now), default);
        Assert.Equal(["HeartbeatSeen", "HealthChanged"], cap.Sent.Select(s => s.Method));
        var expected = LiveGroups.ForEvent("T1", "Dubai", 1);
        Assert.All(cap.Sent, s => Assert.Equal(expected, s.Groups));
        Assert.DoesNotContain(cap.Sent.SelectMany(s => s.Groups), g => g.StartsWith("alerts:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_null_notifier_ignores_the_new_messages()
    {
        IDashboardNotifier n = new NullDashboardNotifier();
        await n.HeartbeatSeenAsync("T1", "R", 1, new HeartbeatSeenDto("T1", "R", DateTimeOffset.UtcNow, 1), default);
        await n.HealthChangedAsync("T1", "R", 1, new HealthChangedDto("T1", "R", null, "Unknown", null, "1.0", DateTimeOffset.UtcNow), default);
    }

    [Fact]
    public void Heartbeat_payload_carries_only_the_minimum()
    {
        var names = typeof(HeartbeatSeenDto).GetProperties().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["Region", "SeenUtc", "Sequence", "TerminalId"], names);
    }
}

/// <summary>Needs ATM360_TEST_SQL (a database deployed from db/*.sql). Skipped, not passed, without it.</summary>
public class FleetMonitoringEndpointTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [SqlFact]
    public async Task Devices_lists_devices_with_state_and_alarm_separately_and_pages()
    {
        var region = Db.Unique("R");
        var a = Db.SeedAtm(region);
        var b = Db.SeedAtm(region);
        var c = f.ClientFor("v", ["Viewer"], all: true);
        var page = await (await c.GetAsync($"/api/v1/devices?region={region}&sort=terminal&dir=desc&pageSize=1")).ReadAsync<PagedResult<DeviceRowDto>>();
        Assert.Equal(2, page.Total);
        var row = Assert.Single(page.Items);
        Assert.Equal(new[] { a.TerminalId, b.TerminalId }.Max(StringComparer.Ordinal), row.TerminalId);
        Assert.Equal("Online", row.State);
        Assert.Equal("Clear", row.Alarm);
    }

    [SqlFact]
    public async Task Devices_never_cross_the_callers_region_scope()
    {
        var mine = Db.Unique("R");
        var other = Db.Unique("R");
        Db.SeedAtm(mine);
        var foreign = Db.SeedAtm(other);
        var c = f.ClientFor("scoped", ["Viewer"], regions: [mine]);
        var page = await (await c.GetAsync("/api/v1/devices?pageSize=100")).ReadAsync<PagedResult<DeviceRowDto>>();
        Assert.DoesNotContain(page.Items, i => i.TerminalId == foreign.TerminalId);
        Assert.Equal(1, page.Total);
    }

    [SqlFact]
    public async Task Devices_reject_unknown_sort_and_filter_values()
    {
        var c = f.ClientFor("v", ["Viewer"], all: true);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/devices?sort=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/devices?state=nope")).StatusCode);
    }

    [SqlFact]
    public async Task Atm_sort_orders_the_whole_result_not_just_the_page()
    {
        var region = Db.Unique("R");
        var seeded = Enumerable.Range(0, 5).Select(_ => Db.SeedAtm(region)).ToList();
        var c = f.ClientFor("v", ["Viewer"], all: true);
        var first = await (await c.GetAsync($"/api/v1/atms?region={region}&sort=terminal&dir=desc&pageSize=2&page=1")).ReadAsync<PagedResult<AtmSummaryDto>>();
        var second = await (await c.GetAsync($"/api/v1/atms?region={region}&sort=terminal&dir=desc&pageSize=2&page=2")).ReadAsync<PagedResult<AtmSummaryDto>>();
        var all = first.Items.Concat(second.Items).Select(x => x.TerminalId).ToList();
        Assert.Equal(all.OrderByDescending(x => x, StringComparer.Ordinal), all);
        Assert.Equal(5, first.Total);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/atms?sort=password")).StatusCode);
    }

    [SqlFact]
    public async Task Atm_list_reports_active_alerts()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        Db.SeedAlert(atm);
        var c = f.ClientFor("v", ["Viewer"], all: true);
        var page = await (await c.GetAsync($"/api/v1/atms?search={atm.TerminalId}")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal(1, Assert.Single(page.Items).ActiveAlerts);
    }

    [SqlFact]
    public async Task Fleet_events_reject_a_bad_cursor_and_a_bad_origin()
    {
        var c = f.ClientFor("v", ["Viewer"], all: true);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/events?cursor=zzz")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/events?origin=history")).StatusCode);
    }

    [SqlFact]
    public async Task Quarantine_needs_the_supervisor_role()
    {
        var viewer = f.ClientFor("v", ["Viewer"], all: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/ingest/quarantine")).StatusCode);
        var anon = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/ingest/quarantine")).StatusCode);
    }
}

public class TrendCalculatorTests
{
    private static readonly DateTime From = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(null, 3600)]
    [InlineData("hour", 3600)]
    [InlineData("DAY", 86400)]
    public void Bucket_names_map_to_steps(string? name, int seconds)
    {
        Assert.True(TrendCalculators.TryStep(name, out var step));
        Assert.Equal(seconds, (int)step.TotalSeconds);
    }

    [Fact]
    public void Unknown_bucket_is_rejected() => Assert.False(TrendCalculators.TryStep("week", out _));

    [Fact]
    public void State_at_an_instant_is_the_last_change_at_or_before_it()
    {
        var t = new ConnectivityTimeline(From, 1, [(From.AddHours(2), 3), (From.AddHours(4), 1)]);
        var pts = TrendCalculators.Connectivity([t], From, From.AddHours(6), TimeSpan.FromHours(1));
        Assert.Equal(6, pts.Count);
        Assert.Equal([1, 1, 0, 0, 1, 1], pts.Select(p => p.Connected));
        Assert.Equal([0, 0, 1, 1, 0, 0], pts.Select(p => p.Disconnected));   // the change instant itself already shows the new state
    }

    [Fact]
    public void Before_the_known_start_an_atm_is_NoHistory_never_Connected()
    {
        var t = new ConnectivityTimeline(From.AddHours(3), 1, []);
        var pts = TrendCalculators.Connectivity([t], From, From.AddHours(5), TimeSpan.FromHours(1));
        Assert.Equal([1, 1, 1, 0, 0], pts.Select(p => p.NoHistory));
        Assert.Equal([0, 0, 0, 1, 1], pts.Select(p => p.Connected));
    }

    [Fact]
    public void The_end_instant_is_exclusive()
    {
        var pts = TrendCalculators.Connectivity([new ConnectivityTimeline(From, 1, [])], From, From.AddHours(3), TimeSpan.FromHours(1));
        Assert.Equal(3, pts.Count);
        Assert.Equal(3, TrendCalculators.PointCount(From, From.AddHours(3), TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Silent_disconnected_and_unknown_are_counted_separately()
    {
        var ts = new[] { new ConnectivityTimeline(From, 2, []), new ConnectivityTimeline(From, 3, []), new ConnectivityTimeline(From, 0, []), new ConnectivityTimeline(From, 1, []) };
        var p = Assert.Single(TrendCalculators.Connectivity(ts, From, From.AddMinutes(30), TimeSpan.FromHours(1)));
        Assert.Equal((1, 1, 1, 1, 0), (p.Connected, p.Silent, p.Disconnected, p.Unknown, p.NoHistory));
    }

    [Fact]
    public void Bucket_start_snaps_to_the_period_origin()
    {
        Assert.Equal(From.AddDays(2), TrendCalculators.BucketStart(From.AddDays(2).AddHours(23), TimeSpan.FromDays(1), From));
        Assert.Equal(From, TrendCalculators.BucketStart(From, TimeSpan.FromDays(1), From));
    }
}

public class AnalyticsWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Without_from_and_to_the_window_is_the_trailing_days_ending_now_as_before()
    {
        var w = AnalyticsEndpoints.Window(null, null, Now, 30);
        Assert.Equal((Now.AddDays(-30), Now, null), (w.From, w.To, w.Error));
    }

    [Fact]
    public void A_custom_window_is_used_as_given()
    {
        var w = AnalyticsEndpoints.Window(Now.AddDays(-10), Now.AddDays(-3), Now, 30);
        Assert.Null(w.Error);
        Assert.Equal((Now.AddDays(-10), Now.AddDays(-3)), (w.From, w.To));
    }

    [Theory]
    [InlineData(-1, -2)]   // reversed
    [InlineData(-5, -5)]   // empty
    [InlineData(-400, -1)] // too long
    [InlineData(-1, 2)]    // future
    public void Bad_windows_are_rejected(int fromDays, int toDays) =>
        Assert.NotNull(AnalyticsEndpoints.Window(Now.AddDays(fromDays), Now.AddDays(toDays), Now, 30).Error);
}

/// <summary>
/// Translation check without a database: EF Core turns the device grid query into SQL for every sort. A query it cannot translate throws here, which is exactly
/// the 500 the lab showed on /devices. This proves translation only, not results (those need ATM360_TEST_SQL).
/// </summary>
public class DeviceQueryTranslationTests
{
    public static IEnumerable<object[]> Sorts() =>
        from f in FleetMonitoringEndpoints.DeviceSorts from d in new[] { false, true } select new object[] { f, d };

    [Theory]
    [MemberData(nameof(Sorts))]
    public void Every_device_sort_translates_to_sql(string field, bool desc)
    {
        var options = new DbContextOptionsBuilder<Atm360DbContext>().UseSqlServer("Server=nowhere;Database=none;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var db = new Atm360DbContext(options);
        var q = FleetMonitoringEndpoints.DeviceQuery(db, db.Atms.Select(a => a.AtmId)).Where(x => x.Region == "R" && x.State == (byte)1 && x.TerminalId.Contains("T"));
        var sql = FleetMonitoringEndpoints.OrderDevices(q, field, desc).Skip(10).Take(25).ToQueryString();
        Assert.Contains("OFFSET", sql);
        Assert.Contains("ORDER BY", sql);
    }
}
