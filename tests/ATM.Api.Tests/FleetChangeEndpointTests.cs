using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.Inventory;
using Atm360.Provisioning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetChangeEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool enabled = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", "true");
        b.UseSetting("FleetManagement:Provisioning:Enabled", enabled.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.RemoveAll<ICaseStore>();
            s.RemoveAll<IChangeStore>();
            s.RemoveAll<IReleaseStore>();
            s.RemoveAll<IReleaseItemVerifier>();
            s.RemoveAll<ProvisioningOptions>();
            s.RemoveAll<CaseService>();
            s.RemoveAll<ChangeService>();
            s.RemoveAll<ReleaseService>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<ICaseStore, InMemoryCaseStore>();
            s.AddSingleton<IChangeStore, InMemoryChangeStore>();
            s.AddSingleton<IReleaseStore, InMemoryReleaseStore>();
            s.AddSingleton<IReleaseItemVerifier, FreeTextOnlyVerifier>();
            s.AddSingleton(new ProvisioningOptions { Enabled = enabled });
            s.AddSingleton<CaseService>();
            s.AddSingleton<ChangeService>();
            s.AddSingleton<ReleaseService>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role) => f.CreateClient().WithToken(ApiFactory.Token(user, [role], null, null, true));

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static object NewChange(string type = "Normal", int startHours = -1, int lengthHours = 48) => new
    {
        title = "Update agents", type, risk = "Medium", bankCode = "BANKA", regionCode = "North", vendor = "Ncr", plannedStartUtc = DateTimeOffset.UtcNow.AddHours(startHours), plannedEndUtc = DateTimeOffset.UtcNow.AddHours(startHours + lengthHours),
    };

    private static async Task<JsonElement> ApprovedChange(WebApplicationFactory<Program> f, string type = "Normal")
    {
        var alice = As(f, "alice", "Administrator");
        var c = await Json(await alice.PostAsJsonAsync("/api/v1/fleet/changes", NewChange(type)));
        var id = c.GetProperty("id").GetGuid();
        var submitted = await Json(await alice.PostAsJsonAsync($"/api/v1/fleet/changes/{id}/submit", new { expectedRevision = c.GetProperty("revision").GetInt64() }));
        var decided = await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/changes/{id}/decide", new { approve = true, note = type == "Emergency" ? "urgent" : null, expectedRevision = submitted.GetProperty("revision").GetInt64() });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        return await Json(decided);
    }

    [Fact]
    public async Task Endpoints_do_not_exist_unless_enabled()
    {
        using var f = Create(enabled: false);
        var admin = As(f, "root", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/changes")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/releases")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/freezes")).StatusCode);
    }

    [Fact]
    public async Task A_change_is_decided_by_someone_else_using_their_own_login()
    {
        using var f = Create();
        var alice = As(f, "alice", "Administrator");
        var created = await alice.PostAsJsonAsync("/api/v1/fleet/changes", NewChange());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var c = await Json(created);
        Assert.StartsWith("CHG-", c.GetProperty("reference").GetString());
        var id = c.GetProperty("id").GetGuid();
        var sub = await Json(await alice.PostAsJsonAsync($"/api/v1/fleet/changes/{id}/submit", new { expectedRevision = c.GetProperty("revision").GetInt64() }));
        var rev = sub.GetProperty("revision").GetInt64();
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/fleet/changes/{id}/decide", new { approve = true, expectedRevision = rev })).StatusCode);
        var ok = await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/changes/{id}/decide", new { approve = true, expectedRevision = rev });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("bob", (await Json(ok)).GetProperty("decidedBy").GetString());
        var events = await Json(await alice.GetAsync($"/api/v1/fleet/changes/{id}/events"));
        Assert.Equal(3, events.GetArrayLength());
    }

    [Fact]
    public async Task A_freeze_blocks_a_normal_change_but_not_an_emergency_one()
    {
        using var f = Create();
        var admin = As(f, "root", "Administrator");
        var fr = await admin.PostAsJsonAsync("/api/v1/fleet/freezes", new { name = "Year end", bankCode = "BANKA", startUtc = DateTimeOffset.UtcNow.AddDays(-1), endUtc = DateTimeOffset.UtcNow.AddDays(5), reason = "Close" });
        Assert.Equal(HttpStatusCode.Created, fr.StatusCode);
        var c = await Json(await As(f, "alice", "Administrator").PostAsJsonAsync("/api/v1/fleet/changes", NewChange()));
        var id = c.GetProperty("id").GetGuid();
        var sub = await Json(await As(f, "alice", "Administrator").PostAsJsonAsync($"/api/v1/fleet/changes/{id}/submit", new { expectedRevision = c.GetProperty("revision").GetInt64() }));
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/changes/{id}/decide", new { approve = true, expectedRevision = sub.GetProperty("revision").GetInt64() })).StatusCode);
        var em = await ApprovedChange(f, "Emergency");
        Assert.True(em.GetProperty("overridesFreeze").GetBoolean());
        Assert.Single((await Json(await admin.GetAsync("/api/v1/fleet/freezes"))).EnumerateArray());
    }

    [Fact]
    public async Task A_release_goes_through_approval_and_rings()
    {
        using var f = Create();
        var change = await ApprovedChange(f);
        var alice = As(f, "alice", "Administrator");
        var created = await alice.PostAsJsonAsync("/api/v1/fleet/releases", new
        {
            name = "Agent update", version = "2.1", bankCode = "BANKA", regionCode = "North", vendor = "Ncr", changeId = change.GetProperty("id").GetGuid(),
            items = new[] { new { kind = "Other", reference = "agent 2.1", description = "agent package" } }, rings = new[] { new { name = "Pilot", soakHours = 0 }, new { name = "Everyone", soakHours = 0 } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var r = await Json(created);
        var id = r.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/fleet/releases/{id}/approve", new { expectedRevision = r.GetProperty("revision").GetInt64() })).StatusCode);
        var bob = As(f, "bob", "Administrator");
        r = await Json(await bob.PostAsJsonAsync($"/api/v1/fleet/releases/{id}/approve", new { expectedRevision = r.GetProperty("revision").GetInt64() }));
        Assert.Equal("Approved", r.GetProperty("state").GetString());
        foreach (var no in new[] { 1, 2 })
        {
            r = await Json(await bob.PostAsJsonAsync($"/api/v1/fleet/releases/{id}/rings/{no}/start", new { expectedRevision = r.GetProperty("revision").GetInt64() }));
            r = await Json(await bob.PostAsJsonAsync($"/api/v1/fleet/releases/{id}/rings/{no}/complete", new { note = "ok", expectedRevision = r.GetProperty("revision").GetInt64() }));
        }

        Assert.Equal("Completed", r.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Firmware_items_are_refused_without_a_catalogue_and_bad_input_is_a_400()
    {
        using var f = Create();
        var change = await ApprovedChange(f);
        var alice = As(f, "alice", "Administrator");
        var body = new
        {
            name = "FW", version = "1", bankCode = "BANKA", changeId = change.GetProperty("id").GetGuid(),
            items = new[] { new { kind = "Firmware", reference = Guid.NewGuid().ToString(), description = "" } }, rings = new[] { new { name = "All", soakHours = 0 } },
        };
        var r = await Json(await alice.PostAsJsonAsync("/api/v1/fleet/releases", body));
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/releases/{r.GetProperty("id").GetGuid()}/approve", new { expectedRevision = r.GetProperty("revision").GetInt64() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/v1/fleet/changes", new { title = "x", type = "Teleport", risk = "Low", bankCode = "BANKA", plannedStartUtc = DateTimeOffset.UtcNow, plannedEndUtc = DateTimeOffset.UtcNow.AddHours(1) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.GetAsync("/api/v1/fleet/changes?state=bogus")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.GetAsync("/api/v1/fleet/releases?state=bogus")).StatusCode);
    }

    [Fact]
    public async Task Writes_need_an_administrator_and_scope_hides_records()
    {
        using var f = Create();
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sam", "Supervisor").PostAsJsonAsync("/api/v1/fleet/changes", NewChange())).StatusCode);
        var c = await Json(await As(f, "alice", "Administrator").PostAsJsonAsync("/api/v1/fleet/changes", NewChange()));
        var scoped = f.CreateClient().WithToken(ApiFactory.Token("viv", ["Viewer"], ["South"], null, false));
        Assert.Equal(HttpStatusCode.NotFound, (await scoped.GetAsync($"/api/v1/fleet/changes/{c.GetProperty("id").GetGuid()}")).StatusCode);
    }
}
