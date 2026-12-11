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

public class FleetCaseEndpointTests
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
            s.RemoveAll<ProvisioningOptions>();
            s.RemoveAll<CaseService>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<ICaseStore, InMemoryCaseStore>();
            s.AddSingleton(new ProvisioningOptions { Enabled = enabled });
            s.AddSingleton<CaseService>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, bool all = true) =>
        f.CreateClient().WithToken(ApiFactory.Token(user, [role], null, null, all));

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<Guid> AddAsset(WebApplicationFactory<Program> f, AssetState state, string? terminal)
    {
        var now = DateTimeOffset.UtcNow;
        var a = new Asset { Id = Guid.NewGuid(), BankCode = "BANKA", RegionCode = "North", AssetTag = "ATM-0001", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "SN1", TerminalId = terminal, CreatedUtc = now, CreatedBy = "t", ModifiedUtc = now, State = state };
        await f.Services.GetRequiredService<IAssetStore>().AddAsync(a, new AssetStateChange(a.Id, null, state, now, "t", null, null, null), CancellationToken.None);
        return a.Id;
    }

    private static async Task<JsonElement> DoSteps(HttpClient c, JsonElement kase)
    {
        var id = kase.GetProperty("id").GetGuid();
        var rev = kase.GetProperty("revision").GetInt64();
        JsonElement cur = kase;
        foreach (var s in kase.GetProperty("steps").EnumerateArray())
        {
            var r = await c.PostAsJsonAsync($"/api/v1/fleet/cases/{id}/steps/{s.GetProperty("key").GetString()}", new { note = "done", expectedRevision = rev });
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            cur = await Json(r);
            rev = cur.GetProperty("revision").GetInt64();
        }

        return cur;
    }

    [Fact]
    public async Task Case_endpoints_do_not_exist_unless_enabled()
    {
        using var f = Create(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "root", "Administrator").GetAsync("/api/v1/fleet/cases")).StatusCode);
    }

    [Fact]
    public async Task Decommissioning_needs_a_second_authenticated_person_at_each_gate()
    {
        using var f = Create();
        var assetId = await AddAsset(f, AssetState.Active, "ATM001");
        var alice = As(f, "alice", "Administrator");
        var opened = await alice.PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Decommissioning", assetId, reason = "End of lease" });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var c = await Json(opened);
        var id = c.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/fleet/cases/{id}/approve", new { expectedRevision = c.GetProperty("revision").GetInt64() })).StatusCode);
        var bob = As(f, "bob", "Administrator");
        var approved = await bob.PostAsJsonAsync($"/api/v1/fleet/cases/{id}/approve", new { expectedRevision = c.GetProperty("revision").GetInt64() });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var a = await Json(approved);
        Assert.Equal("bob", a.GetProperty("approvedBy").GetString());

        var worked = await DoSteps(alice, a);
        var rev = worked.GetProperty("revision").GetInt64();
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/fleet/cases/{id}/complete", new { expectedRevision = rev })).StatusCode);
        var done = await As(f, "carol", "Administrator").PostAsJsonAsync($"/api/v1/fleet/cases/{id}/complete", new { expectedRevision = rev });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal("Completed", (await Json(done)).GetProperty("state").GetString());

        var asset = f.Services.GetRequiredService<AssetService>();
        Assert.Equal(AssetState.Decommissioned, (await asset.GetAsync(assetId, FleetScope.All, CancellationToken.None)).Value!.State);
        var events = await Json(await alice.GetAsync($"/api/v1/fleet/cases/{id}/events"));
        Assert.Equal("Opened", events.EnumerateArray().First().GetProperty("action").GetString());
    }

    [Fact]
    public async Task The_asset_state_endpoint_still_refuses_dual_control_moves()
    {
        using var f = Create();
        var assetId = await AddAsset(f, AssetState.Active, "ATM001");
        var r = await As(f, "alice", "Administrator").PostAsJsonAsync($"/api/v1/fleet/assets/{assetId}/state", new { to = "Decommissioning", expectedVersion = 1, reason = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task Provisioning_case_activates_the_asset_when_a_second_person_completes_it()
    {
        using var f = Create();
        var assetId = await AddAsset(f, AssetState.InStock, "ATM001");
        var alice = As(f, "alice", "Administrator");
        var c = await Json(await alice.PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Provisioning", assetId, reason = "New branch" }));
        var worked = await DoSteps(alice, c);
        var id = worked.GetProperty("id").GetGuid();
        var r = await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/cases/{id}/complete", new { expectedRevision = worked.GetProperty("revision").GetInt64() });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var asset = f.Services.GetRequiredService<AssetService>();
        Assert.Equal(AssetState.Active, (await asset.GetAsync(assetId, FleetScope.All, CancellationToken.None)).Value!.State);
    }

    [Fact]
    public async Task Writes_need_an_administrator_and_bad_input_is_a_400()
    {
        using var f = Create();
        var assetId = await AddAsset(f, AssetState.InStock, null);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sam", "Supervisor").PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Provisioning", assetId, reason = "x" })).StatusCode);
        var admin = As(f, "alice", "Administrator");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Teleport", assetId, reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Provisioning", assetId, reason = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Provisioning", assetId = Guid.NewGuid(), reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/fleet/cases?state=bogus")).StatusCode);
    }

    [Fact]
    public async Task A_caller_outside_the_scope_cannot_see_the_case()
    {
        using var f = Create();
        var assetId = await AddAsset(f, AssetState.InStock, null);
        var c = await Json(await As(f, "alice", "Administrator").PostAsJsonAsync("/api/v1/fleet/cases", new { kind = "Provisioning", assetId, reason = "x" }));
        var scoped = f.CreateClient().WithToken(ApiFactory.Token("viv", ["Viewer"], ["South"], null, false));
        Assert.Equal(HttpStatusCode.NotFound, (await scoped.GetAsync($"/api/v1/fleet/cases/{c.GetProperty("id").GetGuid()}")).StatusCode);
    }
}
