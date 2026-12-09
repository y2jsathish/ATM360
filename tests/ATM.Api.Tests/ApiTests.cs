using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using System.Net;
using System.Text.Json;
using Atm360.Api;
using Atm360.Api.Contracts;
using Atm360.Server.Data;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Atm360.Api.Tests;

public class ReferenceAndSecurityTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [SqlFact]
    public void Contract_names_match_the_deployed_ref_tables()
    {
        var tables = new Dictionary<string, string>
        {
            ["vendorType"] = "VendorType", ["deviceState"] = "DeviceState", ["alarmState"] = "AlarmState", ["cashState"] = "CashState", ["healthState"] = "HealthState",
            ["connectivity"] = "ConnectivityState", ["operational"] = "OperationalState", ["deviceClass"] = "DeviceClass", ["severity"] = "SeverityLevel",
            ["alertState"] = "AlertState", ["alertAction"] = "AlertAction", ["eventClass"] = "EventClass", ["siteCriticality"] = "SiteCriticality", ["cassetteType"] = "CassetteType",
        };
        Assert.Equal(tables.Keys.Order(), RefNames.All.Keys.Order());
        using var c = Db.Open();
        foreach (var (key, table) in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT Value, Name FROM ref.{table}";
            using var r = cmd.ExecuteReader();
            var db = new Dictionary<byte, string>();
            while (r.Read())
            {
                db[r.GetByte(0)] = r.GetString(1);
            }

            Assert.True(db.OrderBy(x => x.Key).SequenceEqual(RefNames.All[key].OrderBy(x => x.Key)), $"{key} differs from ref.{table}");
        }
    }

    [SqlFact]
    public async Task Everything_requires_a_token_except_health_and_openapi()
    {
        var anon = f.CreateClient();
        foreach (var url in new[] { "/api/v1/fleet/summary", "/api/v1/atms", "/api/v1/atms/X", "/api/v1/alerts", "/api/v1/reference", "/api/v1/fleet/cash-attention" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(url)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [SqlFact]
    public async Task A_token_without_a_known_role_is_forbidden()
    {
        var c = f.ClientFor("nobody", ["Intruder"], all: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/atms")).StatusCode);
    }

    [SqlFact]
    public async Task A_token_signed_with_another_key_is_rejected()
    {
        var c = f.CreateClient();
        var bad = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["roles"] = new[] { "Administrator" }, ["atm360_scope_all"] = "true" },
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("another-key-another-key-another-key-0000")), "HS256"),
        });
        c.DefaultRequestHeaders.Authorization = new("Bearer", bad);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/atms")).StatusCode);
    }

    [SqlFact]
    public async Task Responses_carry_security_headers_and_the_reference_lists_every_table()
    {
        var c = f.ClientFor("v", ["Viewer"]);
        var r = await c.GetAsync("/api/v1/reference");
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-store", r.Headers.GetValues("Cache-Control").Single());
        var dto = await r.ReadAsync<ReferenceDto>();
        Assert.Equal(RefNames.All.Count, dto.Tables.Count);
    }

    [SqlFact]
    public async Task OpenApi_document_describes_the_surface_and_the_bearer_scheme()
    {
        var doc = JsonDocument.Parse(await f.CreateClient().GetStringAsync("/openapi/v1.json")).RootElement;
        var paths = doc.GetProperty("paths");
        foreach (var p in new[] { "/api/v1/atms", "/api/v1/atms/{terminalId}", "/api/v1/atms/{terminalId}/events", "/api/v1/alerts/{alertId}/acknowledge", "/api/v1/ingest/events", "/api/v1/fleet/summary" })
        {
            Assert.True(paths.TryGetProperty(p, out _), p);
        }

        Assert.Equal("bearer", doc.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer").GetProperty("scheme").GetString());
    }

    [Fact]
    public void Startup_refuses_the_development_signing_key_outside_development()
    {
        using var prod = new ApiFactory().WithWebHostBuilder(b => b.UseEnvironment("Production"));
        var ex = Assert.Throws<InvalidOperationException>(() => prod.CreateClient());
        Assert.Contains("DevelopmentSigningKey", ex.ToString());
    }
}

public class ReadApiTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static string NewRegion() => Db.Unique("R");

    [SqlFact]
    public async Task Atm_detail_maps_devices_cassettes_health_and_heartbeat_from_the_real_schema()
    {
        var atm = Db.SeedAtm(NewRegion(), vendor: 2);
        var c = f.ClientFor("v", ["Viewer"], all: true);
        var d = await (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}")).ReadAsync<AtmDetailDto>();
        Assert.Equal("NCR", d.Summary.Vendor);
        Assert.Equal("InService", d.Summary.Operational);
        Assert.Equal("Connected", d.Summary.Connectivity);
        Assert.Equal(88, d.Summary.HealthScore);
        Assert.Equal("Healthy", d.Summary.HealthState);
        Assert.NotNull(d.Summary.LastSeenUtc);
        Assert.Equal("AE", d.Country);
        var dev = Assert.Single(d.Devices);
        Assert.Equal("CashDispenser", dev.LogicalName);
        Assert.Equal("CashDispenser", dev.DeviceClass);
        Assert.Equal("Online", dev.Status!.State);
        var cass = Assert.Single(dev.Cassettes);
        Assert.Equal("Dispense", cass.CassetteType);
        Assert.Equal(200, cass.NoteCount);
        Assert.Equal(10.00m, cass.PercentFull);   // computed column, read back from the database
        Assert.Equal("Low", cass.CashState);
        Assert.Equal(DateTimeKind.Utc, cass.ObservedUtc.UtcDateTime.Kind);
        Assert.Equal(TimeSpan.Zero, cass.ObservedUtc.Offset);
    }

    [SqlFact]
    public async Task Unknown_terminal_is_404_with_problem_details()
    {
        var r = await f.ClientFor("v", ["Viewer"], all: true).GetAsync("/api/v1/atms/NOPE-" + Guid.NewGuid().ToString("N")[..6]);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType!.MediaType);
    }

    [SqlFact]
    public async Task Scope_is_enforced_for_lists_details_events_and_alerts()
    {
        var mine = Db.SeedAtm(NewRegion(), 1);
        var theirs = Db.SeedAtm(NewRegion(), 1);
        var alertMine = Db.SeedAlert(mine);
        var alertTheirs = Db.SeedAlert(theirs);
        var c = f.ClientFor("v", ["Viewer"], regions: [mine.Region]);

        var list = await (await c.GetAsync("/api/v1/atms?pageSize=200")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal([mine.TerminalId], list.Items.Select(i => i.TerminalId).ToArray());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/v1/atms/{mine.TerminalId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/atms/{theirs.TerminalId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/atms/{theirs.TerminalId}/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/atms/{theirs.TerminalId}/health-history")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/atms/{theirs.TerminalId}/cash-history")).StatusCode);

        var alerts = await (await c.GetAsync("/api/v1/alerts?pageSize=200")).ReadAsync<PagedResult<AlertDto>>();
        Assert.Equal([alertMine], alerts.Items.Select(a => a.AlertId).ToArray());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/v1/alerts/{alertMine}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/alerts/{alertTheirs}")).StatusCode);
    }

    [SqlFact]
    public async Task A_token_with_no_scope_claims_sees_nothing()
    {
        Db.SeedAtm(NewRegion());
        var c = f.ClientFor("v", ["Viewer"]);
        var list = await (await c.GetAsync("/api/v1/atms")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal(0, list.Total);
        var fleet = await (await c.GetAsync("/api/v1/fleet/summary")).ReadAsync<FleetSummaryDto>();
        Assert.Equal(0, fleet.TotalAtms);
        Assert.Empty(await (await c.GetAsync("/api/v1/fleet/cash-attention")).ReadAsync<List<CashAttentionDto>>());
    }

    [SqlFact]
    public async Task Vendor_scope_narrows_within_a_region()
    {
        var region = NewRegion();
        var ncr = Db.SeedAtm(region, 2);
        var dn = Db.SeedAtm(region, 1);
        var c = f.ClientFor("v", ["Viewer"], regions: [region], vendors: ["NCR"]);
        var list = await (await c.GetAsync("/api/v1/atms")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal([ncr.TerminalId], list.Items.Select(i => i.TerminalId).ToArray());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/v1/atms/{dn.TerminalId}")).StatusCode);
    }

    [SqlFact]
    public async Task List_filters_search_and_paging_work_and_bad_filters_are_400()
    {
        var region = NewRegion();
        var a = Db.SeedAtm(region, 1, Db.Unique("AAA"));
        var b = Db.SeedAtm(region, 2, Db.Unique("BBB"), operational: 3, connectivity: 3);
        var c = f.ClientFor("v", ["Viewer"], regions: [region]);

        var all = await (await c.GetAsync("/api/v1/atms")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal(2, all.Total);
        Assert.Equal([a.TerminalId, b.TerminalId], all.Items.Select(i => i.TerminalId).ToArray());   // ordered by terminal id

        var oos = await (await c.GetAsync("/api/v1/atms?operational=OutOfService")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal([b.TerminalId], oos.Items.Select(i => i.TerminalId).ToArray());
        var byVendor = await (await c.GetAsync("/api/v1/atms?vendor=DN")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal([a.TerminalId], byVendor.Items.Select(i => i.TerminalId).ToArray());
        var disc = await (await c.GetAsync("/api/v1/atms?connectivity=Disconnected")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal([b.TerminalId], disc.Items.Select(i => i.TerminalId).ToArray());
        var found = await (await c.GetAsync("/api/v1/atms?search=" + b.TerminalId[..6])).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal([b.TerminalId], found.Items.Select(i => i.TerminalId).ToArray());

        var page2 = await (await c.GetAsync("/api/v1/atms?page=2&pageSize=1")).ReadAsync<PagedResult<AtmSummaryDto>>();
        Assert.Equal(2, page2.Total);
        Assert.Equal([b.TerminalId], page2.Items.Select(i => i.TerminalId).ToArray());

        foreach (var bad in new[] { "vendor=Acme", "operational=Sleeping", "connectivity=Maybe", "health=Great", "search=" + new string('x', 65) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/atms?" + bad)).StatusCode);
        }
    }

    [SqlFact]
    public async Task Fleet_summary_counts_only_the_visible_atms_and_live_alerts()
    {
        var region = NewRegion();
        var a = Db.SeedAtm(region, 1);
        var b = Db.SeedAtm(region, 2, operational: 3);
        Db.SeedAlert(a, severity: 5);
        Db.SeedAlert(b, severity: 3);
        Db.SeedAlert(b, state: 4, severity: 5);   // resolved: not live
        var s = await (await f.ClientFor("v", ["Viewer"], regions: [region]).GetAsync("/api/v1/fleet/summary")).ReadAsync<FleetSummaryDto>();
        Assert.Equal(2, s.TotalAtms);
        Assert.Equal(2, s.OpenAlerts);
        Assert.Equal(1, s.CriticalOpenAlerts);
        Assert.Equal(1, s.ByOperational.Single(x => x.Name == "InService").Count);
        Assert.Equal(1, s.ByOperational.Single(x => x.Name == "OutOfService").Count);
        Assert.Equal(1, s.ByVendor.Single(x => x.Name == "NCR").Count);
        Assert.Equal(2, Assert.Single(s.ByRegion, x => x.Name == region).Count);
    }

    [SqlFact]
    public async Task Cash_attention_lists_low_cassettes_only_for_visible_atms()
    {
        var region = NewRegion();
        var a = Db.SeedAtm(region);   // seeded with CashState 2 = Low
        var other = Db.SeedAtm(NewRegion());
        var rows = await (await f.ClientFor("v", ["Viewer"], regions: [region]).GetAsync("/api/v1/fleet/cash-attention")).ReadAsync<List<CashAttentionDto>>();
        var row = Assert.Single(rows);
        Assert.Equal(a.TerminalId, row.TerminalId);
        Assert.Equal("Low", row.CashState);
        Assert.Equal("Dispense", row.CassetteType);
        Assert.DoesNotContain(rows, r => r.TerminalId == other.TerminalId);
    }

    [SqlFact]
    public async Task Health_and_cash_history_are_returned_in_time_order_within_the_window()
    {
        var atm = Db.SeedAtm(NewRegion());
        var now = DateTime.UtcNow;
        foreach (var (mins, score) in new[] { (-30, 70), (-10, 80), (-20, 75) })
        {
            Db.Exec("INSERT core.ATMHealthHistory (CalculatedUtc, AtmId, OverallScore, HealthState, AlgorithmVersion) VALUES (@t, @a, @s, 1, N'1.0')", ("@t", now.AddMinutes(mins)), ("@a", atm.AtmId), ("@s", score));
        }

        Db.Exec("INSERT core.CashLevelHistory (ObservedUtc, CassetteId, AtmId, NoteCount, Capacity, CashState, Replenished) VALUES (@t, @c, @a, 150, 2000, 2, 0)", ("@t", now.AddMinutes(-5)), ("@c", atm.CassetteId), ("@a", atm.AtmId));
        var c = f.ClientFor("v", ["Viewer"], all: true);
        var h = await (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/health-history")).ReadAsync<List<HealthPointDto>>();
        Assert.Equal([70, 75, 80], h.Select(p => p.Overall).ToArray());
        var cash = await (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/cash-history")).ReadAsync<List<CashPointDto>>();
        Assert.Equal(150, Assert.Single(cash).NoteCount);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/health-history?from={Uri.EscapeDataString(now.AddDays(-60).ToString("o"))}")).StatusCode);
    }

    [SqlFact]
    public async Task Events_page_by_cursor_filter_by_severity_and_reject_bad_windows()
    {
        var atm = Db.SeedAtm(NewRegion());
        var t0 = DateTime.UtcNow.AddMinutes(-60);
        for (var i = 1; i <= 25; i++)
        {
            Db.Exec(
                "INSERT evt.HardwareEvents (OccurredUtc, AtmId, AgentSequence, EventId, DeviceId, VendorType, EventClass, EventType, Severity, DeviceTimeUtc, ReceivedUtc) VALUES (@o, @a, @s, NEWID(), @d, 1, 3, @t, @sev, @o, SYSUTCDATETIME())",
                ("@o", t0.AddMinutes(i)), ("@a", atm.AtmId), ("@s", i), ("@d", atm.DispenserId), ("@t", i % 5 == 0 ? "DoorOpened" : "CashLow"), ("@sev", i % 5 == 0 ? 5 : 2));
        }

        var c = f.ClientFor("v", ["Viewer"], all: true);
        var seen = new List<long>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = $"/api/v1/atms/{atm.TerminalId}/events?limit=10" + (cursor is null ? "" : "&cursor=" + cursor);
            var page = await (await c.GetAsync(url)).ReadAsync<CursorPage<EventDto>>();
            seen.AddRange(page.Items.Select(e => e.Sequence));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 10);
        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Range(1, 25).Reverse().Select(x => (long)x).ToArray(), seen.ToArray());   // newest first, no gaps, no repeats

        var severe = await (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/events?minSeverity=Critical")).ReadAsync<CursorPage<EventDto>>();
        Assert.Equal(5, severe.Items.Count);
        Assert.All(severe.Items, e => { Assert.Equal("DoorOpened", e.EventType); Assert.Equal("CashDispenser", e.Device); Assert.Equal("DieboldNixdorf", e.Vendor); });
        var typed = await (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/events?type=CashLow&limit=200")).ReadAsync<CursorPage<EventDto>>();
        Assert.Equal(20, typed.Items.Count);

        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/events?cursor=garbage")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/events?minSeverity=Bad")).StatusCode);
        var from = Uri.EscapeDataString(DateTime.UtcNow.AddDays(-60).ToString("o"));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/events?from={from}")).StatusCode);
        var to = Uri.EscapeDataString(DateTime.UtcNow.AddDays(-2).ToString("o"));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"/api/v1/atms/{atm.TerminalId}/events?from={Uri.EscapeDataString(DateTime.UtcNow.ToString("o"))}&to={to}")).StatusCode);
    }

    [SqlFact]
    public async Task Alert_list_defaults_to_live_and_filters_by_state_severity_and_terminal()
    {
        var region = NewRegion();
        var atm = Db.SeedAtm(region);
        var open = Db.SeedAlert(atm, 1, 5);
        var ack = Db.SeedAlert(atm, 2, 3);
        var resolved = Db.SeedAlert(atm, 4, 4);
        var c = f.ClientFor("v", ["Viewer"], regions: [region]);

        var live = await (await c.GetAsync("/api/v1/alerts")).ReadAsync<PagedResult<AlertDto>>();
        Assert.Equal([open, ack], live.Items.Select(a => a.AlertId).ToArray());   // severity descending
        var all = await (await c.GetAsync("/api/v1/alerts?state=All")).ReadAsync<PagedResult<AlertDto>>();
        Assert.Equal(3, all.Total);
        var res = await (await c.GetAsync("/api/v1/alerts?state=Resolved")).ReadAsync<PagedResult<AlertDto>>();
        Assert.Equal(resolved, Assert.Single(res.Items).AlertId);
        var sev = await (await c.GetAsync("/api/v1/alerts?minSeverity=Major")).ReadAsync<PagedResult<AlertDto>>();
        Assert.Equal([open], sev.Items.Select(a => a.AlertId).ToArray());
        var term = await (await c.GetAsync($"/api/v1/alerts?state=All&terminalId={atm.TerminalId}")).ReadAsync<PagedResult<AlertDto>>();
        Assert.Equal(3, term.Total);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/alerts?state=Maybe")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/api/v1/alerts?minSeverity=Maybe")).StatusCode);
    }
}

public class AlertCommandTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static (Db.SeededAtm Atm, Guid Alert) NewAlert(byte state = 1)
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        return (atm, Db.SeedAlert(atm, state));
    }

    private HttpClient Op(string region, string user = "olivia") => f.ClientFor(user, ["Operator"], regions: [region]);

    private static long AuditCount(Guid alert) => Db.Scalar<long>("SELECT COUNT(*) FROM aud.AuditLog WHERE EntityType = 'Alert' AND EntityId = @id", ("@id", alert.ToString()));

    [SqlFact]
    public async Task Acknowledge_updates_the_alert_writes_history_and_one_audit_record()
    {
        var (atm, id) = NewAlert();
        var c = Op(atm.Region);
        var r = await c.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", new { note = "on it" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var a = await r.ReadAsync<AlertDto>();
        Assert.Equal("Acknowledged", a.State);
        Assert.Equal("olivia", a.AcknowledgedBy);
        Assert.NotNull(a.AcknowledgedUtc);
        Assert.Equal($"\"{a.ETag}\"", r.Headers.ETag!.Tag);
        Assert.NotEmpty(r.Headers.GetValues("X-Correlation-Id"));

        var detail = await (await c.GetAsync($"/api/v1/alerts/{id}")).ReadAsync<AlertDetailDto>();
        var h = Assert.Single(detail.History);
        Assert.Equal(("Acknowledged", "Open", "Acknowledged", "olivia", "on it"), (h.Action, h.FromState, h.ToState, h.Actor, h.Notes));
        Assert.Equal(1, AuditCount(id));
        Assert.Equal("AlertAcknowledged", Db.Scalar<string>("SELECT TOP 1 Action FROM aud.AuditLog WHERE EntityId = @id", ("@id", id.ToString())));
        Assert.Equal("User", Db.Scalar<string>("SELECT TOP 1 ActorType FROM aud.AuditLog WHERE EntityId = @id", ("@id", id.ToString())));
    }

    [SqlFact]
    public async Task Repeating_a_command_is_a_no_op_with_no_second_history_or_audit_row()
    {
        var (atm, id) = NewAlert();
        var c = Op(atm.Region);
        Assert.Equal(HttpStatusCode.OK, (await c.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null)).StatusCode);
        Assert.Equal(1, AuditCount(id));
        Assert.Single((await (await c.GetAsync($"/api/v1/alerts/{id}")).ReadAsync<AlertDetailDto>()).History);
    }

    [SqlFact]
    public async Task Roles_gate_each_command()
    {
        var (atm, id) = NewAlert();
        var until = DateTimeOffset.UtcNow.AddHours(2);
        var viewer = f.ClientFor("vic", ["Viewer"], regions: [atm.Region]);
        var op = Op(atm.Region);
        var sup = f.ClientFor("sam", ["Supervisor"], regions: [atm.Region]);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostJsonAsync($"/api/v1/alerts/{id}/suppress", new { until, reason = "maintenance" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostJsonAsync($"/api/v1/alerts/{id}/reopen", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await sup.PostJsonAsync($"/api/v1/alerts/{id}/suppress", new { until, reason = "maintenance" })).StatusCode);
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM alr.AlertHistory h JOIN alr.Alerts a ON a.AlertId = h.AlertId WHERE a.AlertUid = @id AND h.Actor IN ('vic')", ("@id", id)));
    }

    [SqlFact]
    public async Task Suppress_validates_reason_and_time_and_unsuppress_reopens()
    {
        var (atm, id) = NewAlert();
        var sup = f.ClientFor("sam", ["Supervisor"], regions: [atm.Region]);
        var url = $"/api/v1/alerts/{id}/suppress";
        Assert.Equal(HttpStatusCode.BadRequest, (await sup.PostJsonAsync(url, new { until = DateTimeOffset.UtcNow.AddHours(1), reason = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sup.PostJsonAsync(url, new { until = DateTimeOffset.UtcNow.AddHours(-1), reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sup.PostJsonAsync(url, new { until = DateTimeOffset.UtcNow.AddDays(30), reason = "too long" })).StatusCode);
        var ok = await sup.PostJsonAsync(url, new { until = DateTimeOffset.UtcNow.AddHours(4), reason = "planned replenishment" });
        var a = await ok.ReadAsync<AlertDto>();
        Assert.Equal("Suppressed", a.State);
        Assert.NotNull(a.SuppressedUntilUtc);
        var back = await (await sup.PostJsonAsync($"/api/v1/alerts/{id}/unsuppress", null)).ReadAsync<AlertDto>();
        Assert.Equal("Open", back.State);
        Assert.Null(back.SuppressedUntilUtc);
        Assert.Equal(2, AuditCount(id));
    }

    [SqlFact]
    public async Task Resolve_needs_a_reason_then_reopen_clears_it_and_illegal_moves_conflict()
    {
        var (atm, id) = NewAlert();
        var op = Op(atm.Region);
        var sup = f.ClientFor("sam", ["Supervisor"], regions: [atm.Region]);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostJsonAsync($"/api/v1/alerts/{id}/resolve", new { reason = " " })).StatusCode);
        var res = await (await op.PostJsonAsync($"/api/v1/alerts/{id}/resolve", new { reason = "cassette replenished" })).ReadAsync<AlertDto>();
        Assert.Equal("Resolved", res.State);
        Assert.Equal("cassette replenished", res.ResolutionReason);
        Assert.NotNull(res.ResolvedUtc);
        Assert.Equal(HttpStatusCode.Conflict, (await op.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null)).StatusCode);
        var open = await (await sup.PostJsonAsync($"/api/v1/alerts/{id}/reopen", new { note = "came back" })).ReadAsync<AlertDto>();
        Assert.Equal("Open", open.State);
        Assert.Null(open.ResolvedUtc);
        Assert.Null(open.ResolutionReason);
        Assert.Equal(HttpStatusCode.Conflict, (await sup.PostJsonAsync($"/api/v1/alerts/{id}/reopen", null)).StatusCode);   // only resolved alerts reopen
        var detail = await (await op.GetAsync($"/api/v1/alerts/{id}")).ReadAsync<AlertDetailDto>();
        Assert.Equal(["Resolved", "Reopened"], detail.History.Select(x => x.Action).ToArray());
    }

    [SqlFact]
    public async Task An_alert_outside_the_callers_scope_looks_like_it_does_not_exist_and_nothing_is_written()
    {
        var (atm, id) = NewAlert();
        var stranger = f.ClientFor("eve", ["Administrator"], regions: [Db.Unique("OTHER")]);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostJsonAsync($"/api/v1/alerts/{Guid.NewGuid()}/acknowledge", null)).StatusCode);
        Assert.Equal(0, AuditCount(id));
        Assert.Equal(1, Db.Scalar<int>("SELECT State FROM alr.Alerts WHERE AlertUid = @id", ("@id", id)));
    }

    [SqlFact]
    public async Task If_Match_protects_against_lost_updates()
    {
        var (atm, id) = NewAlert();
        var c = Op(atm.Region);
        var get = await c.GetAsync($"/api/v1/alerts/{id}");
        var etag = get.Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await c.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null, "\"AAAAAAAAAAA=\"")).StatusCode);
        Assert.Equal(1, Db.Scalar<int>("SELECT State FROM alr.Alerts WHERE AlertUid = @id", ("@id", id)));
        var ok = await c.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null, etag);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        // the old tag is now stale
        var stale = await c.PostJsonAsync($"/api/v1/alerts/{id}/resolve", new { reason = "x" }, etag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.NotNull(stale.Headers.ETag);
    }

    [SqlFact]
    public async Task A_change_that_lands_between_read_and_save_is_reported_as_a_conflict_not_overwritten()
    {
        var (atm, id) = NewAlert();
        // Simulate another writer by changing the row from inside the request: a second command wins the race.
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Atm360DbContext>();
        var alert = db.Alerts.Single(a => a.AlertUid == id);
        Db.Exec("UPDATE alr.Alerts SET Title = N'changed elsewhere' WHERE AlertUid = @id", ("@id", id));   // bumps rowversion after our read
        alert.State = Ref.AlertState.Acknowledged;
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        Assert.Equal(1, Db.Scalar<int>("SELECT State FROM alr.Alerts WHERE AlertUid = @id", ("@id", id)));
    }

    [SqlFact]
    public async Task Reopening_into_a_slot_taken_by_a_newer_live_alert_conflicts()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var type = "DupType" + Guid.NewGuid().ToString("N")[..5];
        var resolved = Db.Scalar<Guid>("INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc, ResolvedUtc, ResolutionReason) OUTPUT INSERTED.AlertUid VALUES (@a, @d, @t, N't', 3, 4, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), N'seed')",
            ("@a", atm.AtmId), ("@d", atm.DispenserId), ("@t", type));
        Db.Exec("INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc) VALUES (@a, @d, @t, N't', 3, 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
            ("@a", atm.AtmId), ("@d", atm.DispenserId), ("@t", type));
        var sup = f.ClientFor("sam", ["Supervisor"], regions: [atm.Region]);
        var r = await sup.PostJsonAsync($"/api/v1/alerts/{resolved}/reopen", null);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal(4, Db.Scalar<int>("SELECT State FROM alr.Alerts WHERE AlertUid = @id", ("@id", resolved)));
        Assert.Equal(0, AuditCount(resolved));   // the audit append rolled back with the failed change
    }

    [SqlFact]
    public async Task The_audit_chain_still_verifies_after_commands()
    {
        var (atm, id) = NewAlert();
        var c = Op(atm.Region);
        await c.PostJsonAsync($"/api/v1/alerts/{id}/acknowledge", null);
        await c.PostJsonAsync($"/api/v1/alerts/{id}/resolve", new { reason = "done" });
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXEC aud.usp_VerifyAuditChain";
        using var r = cmd.ExecuteReader();
        Assert.False(r.Read(), "audit chain has broken rows");
    }
}

public class IngestTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static IngestEventDto Evt(long seq, DateTimeOffset? at = null, string type = "CashLow", string? device = "CashDispenser") => new()
    {
        EventId = Guid.NewGuid(), Sequence = seq, OccurredUtc = at ?? DateTimeOffset.UtcNow.AddMinutes(-10).AddSeconds(seq), DeviceId = device, EventClass = 3, EventType = type, Severity = 3,
    };

    private static object Batch(string terminal, params IngestEventDto[] events) => new { terminalId = terminal, events };

    private static long Stored(Db.SeededAtm a) => Db.Scalar<long>("SELECT COUNT(*) FROM evt.HardwareEvents WHERE AtmId = @a", ("@a", a.AtmId));

    [SqlFact]
    public async Task Events_are_accepted_once_and_redelivery_is_absorbed()
    {
        var atm = Db.SeedAtm(Db.Unique("R"), 3);
        var c = f.AgentClient(atm.TerminalId);
        var events = Enumerable.Range(1, 5).Select(i => Evt(i)).ToArray();

        var first = await (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, events))).ReadAsync<IngestEventsResult>();
        Assert.Equal((5, 0, 0, 5), (first.Accepted, first.Duplicates, first.Quarantined, first.LastAcceptedSequence));
        Assert.Equal(5, Stored(atm));

        var again = await (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, events))).ReadAsync<IngestEventsResult>();
        Assert.Equal((0, 5, 0), (again.Accepted, again.Duplicates, again.Quarantined));
        Assert.Equal(5, Stored(atm));

        // a partly overlapping batch stores only the new rows (exercises the row-by-row fallback)
        var more = events.TakeLast(2).Concat(Enumerable.Range(6, 3).Select(i => Evt(i))).ToArray();
        var mixed = await (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, more))).ReadAsync<IngestEventsResult>();
        Assert.Equal((3, 2), (mixed.Accepted, mixed.Duplicates));
        Assert.Equal(8, Stored(atm));
    }

    [SqlFact]
    public async Task A_large_batch_is_split_into_statements_and_a_redelivery_with_one_new_row_stores_only_that_row()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        using var big = f.WithWebHostBuilder(b => b.UseSetting("Api:Ingest:MaxBatchSize", "400"));
        var c = big.CreateClient();
        c.DefaultRequestHeaders.Add(CertificateInjector.Header, atm.TerminalId);
        var events = Enumerable.Range(1, 250).Select(i => Evt(i)).ToArray();
        var first = await (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, events))).ReadAsync<IngestEventsResult>();
        Assert.Equal((250, 0), (first.Accepted, first.Duplicates));
        Assert.Equal(250, Stored(atm));
        var plus = events.Append(Evt(251)).ToArray();
        var second = await (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, plus))).ReadAsync<IngestEventsResult>();
        Assert.Equal((1, 250), (second.Accepted, second.Duplicates));
        Assert.Equal(251, Stored(atm));
    }

    [SqlFact]
    public async Task Stored_rows_carry_the_vendor_device_and_server_side_fields()
    {
        var atm = Db.SeedAtm(Db.Unique("R"), 4);
        var e = Evt(1);
        e.Attributes = new() { ["unit"] = "1" };
        e.IsReplay = true;
        e.CorrelationKey = "corr-1";
        e.DeviceState = 5;
        Assert.Equal(HttpStatusCode.OK, (await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, e))).StatusCode);
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT VendorType, DeviceId, Replayed, CorrelationKey, Attributes, DeviceState, EventClass, DATEDIFF(SECOND, ReceivedUtc, SYSUTCDATETIME()) FROM evt.HardwareEvents WHERE AtmId = @a";
        cmd.Parameters.AddWithValue("@a", atm.AtmId);
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(4, r.GetByte(0));
        Assert.Equal(atm.DispenserId, r.GetInt32(1));
        Assert.True(r.GetBoolean(2));
        Assert.Equal("corr-1", r.GetString(3));
        Assert.Contains("\"unit\":\"1\"", r.GetString(4));
        Assert.Equal(5, r.GetByte(5));
        Assert.Equal(3, r.GetByte(6));
        Assert.InRange(r.GetInt32(7), 0, 60);
    }

    [SqlFact]
    public async Task Duplicates_inside_one_batch_are_counted_not_stored_twice()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var r = await (await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, Evt(1, at), Evt(1, at), Evt(2, at)))).ReadAsync<IngestEventsResult>();
        Assert.Equal((2, 1), (r.Accepted, r.Duplicates));
        Assert.Equal(2, Stored(atm));
    }

    [SqlFact]
    public async Task Bad_events_are_quarantined_by_hash_and_the_good_ones_still_land()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var forbidden = Evt(2);
        forbidden.Attributes = new() { ["pan"] = "4111111111111111" };
        var batch = new[]
        {
            Evt(1),
            forbidden,
            Evt(3, DateTimeOffset.UtcNow.AddDays(-90)),
            Evt(4, device: "Ghost"),
            new IngestEventDto { EventId = Guid.NewGuid(), Sequence = 5, OccurredUtc = DateTimeOffset.UtcNow.AddMinutes(-1), EventType = "Bad Type!", Severity = 3 },
        };
        var r = await (await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, batch))).ReadAsync<IngestEventsResult>();
        Assert.Equal((1, 4), (r.Accepted, r.Quarantined));
        Assert.Equal(1, Stored(atm));

        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ReasonCode, Details, PayloadHash, PayloadLength FROM evt.QuarantinedEvents WHERE AtmId = @a ORDER BY QuarantineId";
        cmd.Parameters.AddWithValue("@a", atm.AtmId);
        using var rd = cmd.ExecuteReader();
        var rows = new List<(string, string?, byte[], int)>();
        while (rd.Read())
        {
            rows.Add((rd.GetString(0), rd.IsDBNull(1) ? null : rd.GetString(1), (byte[])rd.GetValue(2), rd.GetInt32(3)));
        }

        Assert.Equal(["ForbiddenField", "TimeOutOfWindow", "UnknownDevice", "SchemaViolation"], rows.Select(x => x.Item1).ToArray());
        Assert.All(rows, x => { Assert.Equal(32, x.Item3.Length); Assert.True(x.Item4 > 0); Assert.DoesNotContain("4111", x.Item2 ?? ""); });
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM evt.QuarantinedEvents WHERE AtmId = @a AND Details LIKE '%4111%'", ("@a", atm.AtmId)));
    }

    [SqlFact]
    public async Task An_agent_may_only_write_for_the_terminal_in_its_certificate()
    {
        var mine = Db.SeedAtm(Db.Unique("R"));
        var other = Db.SeedAtm(Db.Unique("R"));
        var c = f.AgentClient(mine.TerminalId);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostJsonAsync("/api/v1/ingest/events", Batch(other.TerminalId, Evt(1)))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostJsonAsync("/api/v1/ingest/heartbeat", new { terminalId = other.TerminalId, sequence = 1 })).StatusCode);
        Assert.Equal(0, Stored(other));
    }

    [SqlFact]
    public async Task Ingest_needs_a_certificate_and_rejects_user_tokens()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        // the certificate handler answers a missing certificate with 403 rather than 401
        var anon = await f.CreateClient().PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, Evt(1)));
        Assert.True(anon.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        var admin = f.ClientFor("root", ["Administrator"], all: true);
        var r = await admin.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, Evt(1)));
        Assert.True(r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        Assert.Equal(0, Stored(atm));
    }

    [SqlFact]
    public async Task A_valid_certificate_cannot_read_the_dashboard_api()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var r = await f.AgentClient(atm.TerminalId).GetAsync("/api/v1/atms");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [SqlFact]
    public async Task Unknown_terminal_empty_oversized_batches_and_missing_ids_are_rejected()
    {
        var ghost = Db.Unique("GHOST");
        Assert.Equal(HttpStatusCode.NotFound, (await f.AgentClient(ghost).PostJsonAsync("/api/v1/ingest/events", Batch(ghost, Evt(1)))).StatusCode);
        var atm = Db.SeedAtm(Db.Unique("R"));
        var c = f.AgentClient(atm.TerminalId);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, Enumerable.Range(1, 51).Select(i => Evt(i)).ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostJsonAsync("/api/v1/ingest/events", Batch(""))).StatusCode);
        Assert.Equal(0, Stored(atm));
    }

    [SqlFact]
    public async Task Heartbeat_updates_the_last_seen_row_and_samples_history()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = DATEADD(HOUR, -3, SYSUTCDATETIME()), LastAgentSequence = 1 WHERE AtmId = @a", ("@a", atm.AtmId));
        var r = await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/heartbeat", new { terminalId = atm.TerminalId, sequence = 99, sessionId = Guid.NewGuid(), uptimeSeconds = 1234, bufferedEventCount = 7, clockOffsetMs = -40 });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.InRange(Math.Abs((DateTimeOffset.UtcNow - (await r.ReadAsync<HeartbeatResult>()).ServerUtc).TotalSeconds), 0, 30);
        Assert.Equal(99, Db.Scalar<long>("SELECT LastAgentSequence FROM core.Heartbeat WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal(7, Db.Scalar<int>("SELECT BufferedEventCount FROM core.Heartbeat WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.InRange(Db.Scalar<int>("SELECT DATEDIFF(SECOND, LastSeenUtc, SYSUTCDATETIME()) FROM core.Heartbeat WHERE AtmId = @a", ("@a", atm.AtmId)), 0, 60);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.HeartbeatSample WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal(HttpStatusCode.BadRequest, (await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/heartbeat", new { terminalId = atm.TerminalId, sequence = -1 })).StatusCode);
    }

    [SqlFact]
    public async Task Ingested_events_are_readable_through_the_dashboard_api()
    {
        var atm = Db.SeedAtm(Db.Unique("R"), 5);
        await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/events", Batch(atm.TerminalId, Evt(1, type: "CashLow"), Evt(2, type: "DoorOpened")));
        var page = await (await f.ClientFor("v", ["Viewer"], all: true).GetAsync($"/api/v1/atms/{atm.TerminalId}/events")).ReadAsync<CursorPage<EventDto>>();
        Assert.Equal(["DoorOpened", "CashLow"], page.Items.Select(e => e.EventType).ToArray());
        Assert.All(page.Items, e => Assert.Equal("OKI", e.Vendor));
    }
}

public class HubTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private HubConnection Connect(string token) => new HubConnectionBuilder()
        .WithUrl(new Uri(f.Server.BaseAddress, "/hubs/dashboard"), o =>
        {
            o.HttpMessageHandlerFactory = _ => f.Server.CreateHandler();
            o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            o.AccessTokenProvider = () => Task.FromResult<string?>(token);
        })
        .Build();

    private static async Task<T> Next<T>(TaskCompletionSource<T> tcs) => await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

    [SqlFact]
    public async Task The_hub_requires_a_token()
    {
        var anon = new HubConnectionBuilder().WithUrl(new Uri(f.Server.BaseAddress, "/hubs/dashboard"), o =>
        {
            o.HttpMessageHandlerFactory = _ => f.Server.CreateHandler();
            o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
        }).Build();
        await Assert.ThrowsAnyAsync<Exception>(() => anon.StartAsync());
    }

    [SqlFact]
    public async Task Joining_outside_ones_scope_is_refused_with_the_same_answer_as_an_unknown_atm()
    {
        var mine = Db.SeedAtm(Db.Unique("R"));
        var theirs = Db.SeedAtm(Db.Unique("R"));
        await using var hub = Connect(ApiFactory.Token("v", ["Viewer"], regions: [mine.Region]));
        await hub.StartAsync();
        await hub.InvokeAsync("JoinAtm", mine.TerminalId);
        var a = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinAtm", theirs.TerminalId));
        var b = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinAtm", "NOPE-" + Guid.NewGuid().ToString("N")[..6]));
        Assert.Equal(a.Message.Split(':').Last().Trim(), b.Message.Split(':').Last().Trim());
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinFleet"));
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinRegion", theirs.Region));
        await hub.InvokeAsync("JoinRegion", mine.Region);
    }

    [SqlFact]
    public async Task A_vendor_restricted_user_cannot_join_region_groups()
    {
        var atm = Db.SeedAtm(Db.Unique("R"), 2);
        await using var hub = Connect(ApiFactory.Token("v", ["Viewer"], regions: [atm.Region], vendors: ["NCR"]));
        await hub.StartAsync();
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinRegion", atm.Region));
        await hub.InvokeAsync("JoinAtm", atm.TerminalId);
    }

    [SqlFact]
    public async Task Subscribers_receive_alert_changes_and_accepted_events_for_their_atm_only()
    {
        var atm = Db.SeedAtm(Db.Unique("R"));
        var other = Db.SeedAtm(atm.Region);
        var alert = Db.SeedAlert(atm);
        var alertSeen = new TaskCompletionSource<AlertDto>();
        var eventsSeen = new TaskCompletionSource<List<EventDto>>();
        var leaked = new List<string>();
        await using var hub = Connect(ApiFactory.Token("v", ["Viewer"], regions: [atm.Region]));
        hub.On<AlertDto>("AlertChanged", a => alertSeen.TrySetResult(a));
        hub.On<List<EventDto>>("EventsAccepted", e => { if (e.Any(x => x.TerminalId != atm.TerminalId)) { leaked.Add("x"); } eventsSeen.TrySetResult(e); });
        await hub.StartAsync();
        await hub.InvokeAsync("JoinAtm", atm.TerminalId);

        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        Assert.Equal(HttpStatusCode.OK, (await op.PostJsonAsync($"/api/v1/alerts/{alert}/acknowledge", null)).StatusCode);
        var a = await Next(alertSeen);
        Assert.Equal((alert, "Acknowledged"), (a.AlertId, a.State));

        var evt = new IngestEventDto { EventId = Guid.NewGuid(), Sequence = 1, OccurredUtc = DateTimeOffset.UtcNow.AddMinutes(-1), EventClass = 3, EventType = "DoorOpened", Severity = 5 };
        await f.AgentClient(atm.TerminalId).PostJsonAsync("/api/v1/ingest/events", new { terminalId = atm.TerminalId, events = new[] { evt } });
        var e = await Next(eventsSeen);
        Assert.Equal("DoorOpened", Assert.Single(e).EventType);

        // an event for a different ATM in the same region must not reach a client that only joined the first ATM
        await f.AgentClient(other.TerminalId).PostJsonAsync("/api/v1/ingest/events", new { terminalId = other.TerminalId, events = new[] { new IngestEventDto { EventId = Guid.NewGuid(), Sequence = 1, OccurredUtc = DateTimeOffset.UtcNow.AddMinutes(-1), EventClass = 3, EventType = "CashLow", Severity = 3 } } });
        await Task.Delay(300);
        Assert.Empty(leaked);
    }
}
