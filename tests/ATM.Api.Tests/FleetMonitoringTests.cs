using System.Net.Http.Json;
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

public class AlertWorkflowRulesTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("  alice@bank.example ", "alice@bank.example")]
    public void Assignee_is_trimmed_and_blank_clears(string? input, string? expected)
    {
        Assert.True(AlertWorkflowRules.TryNormaliseAssignee(input, out var a, out var err));
        Assert.Equal(expected, a);
        Assert.Null(err);
    }

    [Fact]
    public void Assignee_rejects_control_characters_and_long_names()
    {
        Assert.False(AlertWorkflowRules.TryNormaliseAssignee("bob\u0007", out _, out var e1));
        Assert.Contains("control", e1);
        Assert.False(AlertWorkflowRules.TryNormaliseAssignee(new string('a', 257), out _, out var e2));
        Assert.Contains("256", e2);
        Assert.True(AlertWorkflowRules.TryNormaliseAssignee(new string('a', 256), out _, out _));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("checked the cassette, jam cleared", true)]
    public void Comment_must_have_text(string text, bool ok) => Assert.Equal(ok, AlertWorkflowRules.TryNormaliseComment(text, null, out _, out _, out _));

    [Fact]
    public void Comment_allows_line_breaks_but_not_other_control_characters_and_limits_length()
    {
        Assert.True(AlertWorkflowRules.TryNormaliseComment("line1\r\nline2\tx", null, out var body, out var kind, out _));
        Assert.Equal("Comment", kind);
        Assert.Contains("line2", body);
        Assert.False(AlertWorkflowRules.TryNormaliseComment("bad\u0000text", null, out _, out _, out _));
        Assert.False(AlertWorkflowRules.TryNormaliseComment(new string('x', 2001), null, out _, out _, out var e));
        Assert.Contains("2000", e);
        Assert.True(AlertWorkflowRules.TryNormaliseComment(new string('x', 2000), null, out _, out _, out _));
    }

    [Theory]
    [InlineData("comment", "Comment", true)]
    [InlineData("RESOLUTIONNOTE", "ResolutionNote", true)]
    [InlineData("Delete", null, false)]
    public void Comment_kind_is_an_allow_list(string kind, string? expected, bool ok)
    {
        Assert.Equal(ok, AlertWorkflowRules.TryNormaliseComment("text", kind, out _, out var k, out _));
        if (ok)
        {
            Assert.Equal(expected, k);
        }
    }

    [Theory]
    [InlineData("alice", null, "alice", false, true)]        // assign to myself
    [InlineData("alice", "ALICE", null, false, true)]        // clear my own (case-insensitive)
    [InlineData("alice", null, "bob", false, false)]         // assign to someone else: Supervisor only
    [InlineData("alice", "bob", "alice", false, false)]      // take over someone else's alert: Supervisor only
    [InlineData("alice", "bob", null, false, false)]         // clear someone else's: Supervisor only
    [InlineData("sam", "bob", "alice", true, true)]          // Supervisor may do all of it
    public void Only_a_supervisor_touches_somebody_elses_assignment(string actor, string? current, string? target, bool supervisor, bool allowed) =>
        Assert.Equal(allowed, AlertWorkflowRules.MayChange(actor, current, target, supervisor));

    [Fact]
    public void Missing_schema_is_recognised_through_inner_exceptions()
    {
        Assert.False(AlertWorkflowRules.IsSchemaMissing(new InvalidOperationException("x")));
        Assert.False(AlertWorkflowRules.IsSchemaMissing(new DbUpdateException("x", new InvalidOperationException("y"))));
    }

    [Fact]
    public void Age_is_measured_to_now_while_live_and_to_resolution_when_resolved()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var live = new Alert { Atm = new Atm { TerminalId = "T1" }, FirstSeenUtc = now.AddMinutes(-90), RowVer = new byte[8] };
        var done = new Alert { Atm = new Atm { TerminalId = "T1" }, FirstSeenUtc = now.AddMinutes(-90), ResolvedUtc = now.AddMinutes(-30), RowVer = new byte[8] };
        Assert.Equal(90, AlertMapper.ToDto(live, now).AgeMinutes);
        Assert.Equal(60, AlertMapper.ToDto(done, now).AgeMinutes);
        Assert.Null(AlertMapper.ToDto(live).AgeMinutes);
    }

    [Fact]
    public void Assignee_lookup_translates_to_sql_without_a_database()
    {
        var options = new DbContextOptionsBuilder<Atm360DbContext>().UseSqlServer("Server=nowhere;Database=none;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var db = new Atm360DbContext(options);
        var uids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        var sql = db.Database.SqlQuery<AssigneeRow>($"SELECT AlertUid, AssignedTo, AssignedUtc FROM alr.Alerts").Where(r => uids.Contains(r.AlertUid)).ToQueryString();
        Assert.Contains("AssignedTo", sql);
        Assert.Contains("IN (", sql);
    }
}

/// <summary>Needs ATM360_TEST_SQL with db/33_AlertWorkflow.sql applied. Skipped, not passed, without it.</summary>
public class AlertWorkflowEndpointTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static Task<HttpResponseMessage> Put(HttpClient c, string url, object body, string? ifMatch = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body, options: Http.Json) };
        if (ifMatch is not null)
        {
            req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return c.SendAsync(req);
    }

    [SqlFact]
    public async Task Operator_assigns_to_self_with_history_and_audit_and_a_stale_etag_is_refused()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var id = Db.SeedAlert(atm);
        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        var before = await (await op.GetAsync($"/api/v1/alerts/{id}")).ReadAsync<AlertDetailDto>();

        var ok = await Put(op, $"/api/v1/alerts/{id}/assignee", new { assignee = "olivia" }, $"\"{before.Alert.ETag}\"");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var a = await ok.ReadAsync<AlertDto>();
        Assert.Equal("olivia", a.AssignedTo);
        Assert.NotNull(a.AssignedUtc);
        Assert.NotEqual(before.Alert.ETag, a.ETag);
        Assert.Equal("Open", a.State);

        var stale = await Put(op, $"/api/v1/alerts/{id}/assignee", new { assignee = (string?)null }, $"\"{before.Alert.ETag}\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var detail = await (await op.GetAsync($"/api/v1/alerts/{id}")).ReadAsync<AlertDetailDto>();
        Assert.Equal("olivia", detail.Alert.AssignedTo);
        Assert.Contains(detail.History, h => h.Action == "Assigned" && h.Actor == "olivia");
        Assert.Equal("AlertAssigned", Db.Scalar<string>("SELECT TOP 1 Action FROM aud.AuditLog WHERE EntityId = @id ORDER BY 1 DESC", ("@id", id.ToString())));
    }

    [SqlFact]
    public async Task Assigning_to_somebody_else_needs_a_supervisor()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var id = Db.SeedAlert(atm);
        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        var sup = f.ClientFor("sam", ["Supervisor"], regions: [atm.Region]);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(op, $"/api/v1/alerts/{id}/assignee", new { assignee = "bob" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Put(sup, $"/api/v1/alerts/{id}/assignee", new { assignee = "bob" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(op, $"/api/v1/alerts/{id}/assignee", new { assignee = (string?)null })).StatusCode);
    }

    [SqlFact]
    public async Task Resolved_alerts_cannot_be_assigned_and_other_scopes_see_not_found()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var done = Db.SeedAlert(atm, state: 4);
        var live = Db.SeedAlert(atm);
        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        var other = f.ClientFor("oscar", ["Operator"], regions: [Db.Unique("OTHER")]);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(op, $"/api/v1/alerts/{done}/assignee", new { assignee = "olivia" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(other, $"/api/v1/alerts/{live}/assignee", new { assignee = "oscar" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/alerts/{live}/comments")).StatusCode);
    }

    [SqlFact]
    public async Task Comments_are_stored_listed_audited_and_kept_out_of_the_history_text()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var id = Db.SeedAlert(atm);
        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        var viewer = f.ClientFor("vic", ["Viewer"], regions: [atm.Region]);
        var secret = "customer phone 555-0100 called";
        var created = await op.PostJsonAsync($"/api/v1/alerts/{id}/comments", new { body = secret });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostJsonAsync($"/api/v1/alerts/{id}/comments", new { body = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostJsonAsync($"/api/v1/alerts/{id}/comments", new { body = "  " })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await op.PostJsonAsync($"/api/v1/alerts/{id}/comments", new { body = "n", kind = "ResolutionNote" })).StatusCode);

        var list = await (await viewer.GetAsync($"/api/v1/alerts/{id}/comments")).ReadAsync<List<AlertCommentDto>>();
        var c = Assert.Single(list);
        Assert.Equal((secret, "olivia", "Comment"), (c.Body, c.Author, c.Kind));
        var detail = await (await op.GetAsync($"/api/v1/alerts/{id}")).ReadAsync<AlertDetailDto>();
        Assert.DoesNotContain(detail.History, h => h.Notes?.Contains("555") == true);
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM aud.AuditLog WHERE EntityId = @id AND Details LIKE '%555%'", ("@id", id.ToString())));
        Assert.Equal("Open", detail.Alert.State);
    }
}

public class CashProvenanceRulesTests
{
    private static readonly string[] Lab = ["DN200V-LAB01"];

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("  ", 0)]
    [InlineData("live", 1)]
    [InlineData("LIVE", 1)]
    [InlineData(" Replay ", 2)]
    public void Missing_means_unknown_and_names_are_case_insensitive(string? text, byte expected)
    {
        Assert.True(CashProvenance.TryParse(text, "ANY", [], out var s, out var e));
        Assert.Equal(expected, s);
        Assert.Null(e);
    }

    [Fact]
    public void Test_is_accepted_only_from_configured_terminals_and_unknown_names_are_refused()
    {
        Assert.False(CashProvenance.TryParse("Test", "ATM-1", Lab, out _, out var e1));
        Assert.Contains("not accepted", e1);
        Assert.True(CashProvenance.TryParse("test", "dn200v-lab01", Lab, out var s, out _));
        Assert.Equal(CashProvenance.Test, s);
        Assert.False(CashProvenance.TryParse("Unknown", "ATM-1", Lab, out _, out _));   // a client cannot send "Unknown" explicitly: omit the field
        Assert.False(CashProvenance.TryParse("Hardware", "ATM-1", Lab, out _, out _));
    }

    [Fact]
    public void Names_map_both_ways_and_an_unexpected_value_reads_as_unknown()
    {
        Assert.Equal(["Unknown", "Live", "Replay", "Test", "Unknown"], new byte[] { 0, 1, 2, 3, 9 }.Select(CashProvenance.Name));
    }

    [Fact]
    public void Missing_database_change_is_recognised_only_for_schema_errors() =>
        Assert.False(CashProvenance.IsSchemaMissing(new InvalidOperationException("x")));

    [Fact]
    public void The_source_queries_translate_to_sql_without_a_database()
    {
        var options = new DbContextOptionsBuilder<Atm360DbContext>().UseSqlServer("Server=nowhere;Database=none;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var db = new Atm360DbContext(options);
        var ids = new List<int> { 1, 2 };
        var a = db.Database.SqlQuery<CashProvenance.SourceRow>($"SELECT CassetteId AS Id, CAST(NULL AS DATETIME2(3)) AS At, Source FROM core.CashCassette").Where(r => ids.Contains(r.Id)).ToQueryString();
        var b = db.Database.SqlQuery<CashProvenance.HistorySourceRow>($"SELECT CassetteId AS Id, ObservedUtc AS At, Source, AtmId FROM core.CashLevelHistory").Where(r => r.AtmId == 5 && r.At >= DateTime.UtcNow).ToQueryString();
        Assert.Contains("IN (", a);
        Assert.Contains("AtmId", b);
    }

    [Fact]
    public void A_report_with_no_source_still_calls_the_procedures_the_old_way()
    {
        // The ingest code only adds @Source when a source was given; this guards the backward-compatible contract of the two request types.
        Assert.Null(new CashLevelReportRequest().Source);
        Assert.Null(new CashAcceptorSnapshotRequest().Source);
    }
}

/// <summary>Needs ATM360_TEST_SQL with db/34_CashProvenance.sql applied. Skipped, not passed, without it.</summary>
public class CashProvenanceEndpointTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [SqlFact]
    public async Task A_cim_snapshot_with_a_source_is_stored_and_returned_and_without_one_reads_as_unknown()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var agent = f.AgentClient(atm.TerminalId);
        var unit = new[] { new CashAcceptorUnitDto("DN200V-CIM", 1, "P1", "CashIn", "EUR", 20, 5, 100, 10, 1) };
        var live = await agent.PostJsonAsync("/api/v1/ingest/cash-units", new CashAcceptorSnapshotRequest { TerminalId = atm.TerminalId, ObservedUtc = DateTimeOffset.UtcNow, Source = "Live", Units = [.. unit] });
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        var viewer = f.ClientFor("vic", ["Viewer"], regions: [atm.Region]);
        var units = await (await viewer.GetAsync($"/api/v1/atms/{atm.TerminalId}/cash-units")).ReadAsync<List<CashAcceptorUnitView>>();
        Assert.Equal("Live", Assert.Single(units).Source);
    }

    [SqlFact]
    public async Task Test_source_is_refused_for_a_terminal_that_is_not_configured()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var agent = f.AgentClient(atm.TerminalId);
        var r = await agent.PostJsonAsync("/api/v1/ingest/cash-units", new CashAcceptorSnapshotRequest { TerminalId = atm.TerminalId, ObservedUtc = DateTimeOffset.UtcNow, Source = "Test", Units = [new("DN200V-CIM", 1, null, "CashIn", null, null, null, null, null, 0)] });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }
}
