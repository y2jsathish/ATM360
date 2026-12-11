using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.Inventory;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool enabled = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", enabled.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, bool all = false, string[]? banks = null, string[]? regions = null) =>
        f.CreateClient().WithToken(ApiFactory.Token(user, [role], regions, null, all, banks));

    private static Task<HttpResponseMessage> Patch(HttpClient c, string url, object body) =>
        c.SendAsync(new HttpRequestMessage(HttpMethod.Patch, url) { Content = JsonContent.Create(body) });

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<Guid> Seed(WebApplicationFactory<Program> f, string bank = "BANKA", string region = "North", string tag = "ATM-0001", string serial = "SN1")
    {
        var admin = As(f, "root", "Administrator", all: true);
        await admin.PostAsJsonAsync("/api/v1/fleet/banks", new { code = bank, name = bank + " bank" });
        await admin.PostAsJsonAsync($"/api/v1/fleet/banks/{bank}/regions", new { code = region, name = region });
        var r = await admin.PostAsJsonAsync("/api/v1/fleet/assets", new { bankCode = bank, regionCode = region, assetTag = tag, vendor = "Ncr", model = "SelfServ 84", serialNumber = serial });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await Json(r)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Fleet_endpoints_do_not_exist_when_fleet_management_is_off()
    {
        using var f = Create(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "root", "Administrator", all: true).GetAsync("/api/v1/fleet/assets")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_is_refused_and_a_user_without_scope_sees_nothing()
    {
        using var f = Create();
        await Seed(f);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/fleet/assets")).StatusCode);
        var none = await Json(await As(f, "vera", "Viewer").GetAsync("/api/v1/fleet/assets"));
        Assert.Empty(none.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Only_administrators_can_write()
    {
        using var f = Create();
        var body = new { bankCode = "BANKA", regionCode = "North", assetTag = "ATM-0002", vendor = "Oki", model = "M", serialNumber = "SN2" };
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sam", "Supervisor", all: true).PostAsJsonAsync("/api/v1/fleet/assets", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "olly", "Operator", all: true).PostAsJsonAsync("/api/v1/fleet/banks", new { code = "X", name = "X" })).StatusCode);
    }

    [Fact]
    public async Task Bank_and_region_scope_limit_what_a_viewer_can_read()
    {
        using var f = Create();
        var id = await Seed(f, "BANKA", "North", "ATM-0001", "SN1");
        await Seed(f, "BANKB", "North", "ATM-0001", "SN9");
        var a = As(f, "ann", "Viewer", banks: ["BANKA"], regions: ["North"]);
        var list = await Json(await a.GetAsync("/api/v1/fleet/assets"));
        var only = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("BANKA", only.GetProperty("bank").GetString());
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync($"/api/v1/fleet/assets/{id}")).StatusCode);

        var other = As(f, "ben", "Viewer", banks: ["BANKB"], regions: ["North"]);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/fleet/assets/{id}")).StatusCode);
        var south = As(f, "sue", "Viewer", banks: ["BANKA"], regions: ["South"]);
        Assert.Equal(HttpStatusCode.NotFound, (await south.GetAsync($"/api/v1/fleet/assets/{id}")).StatusCode);
    }

    [Fact]
    public async Task Duplicate_serial_is_a_conflict_and_a_stale_version_is_a_conflict()
    {
        using var f = Create();
        var id = await Seed(f);
        var admin = As(f, "root", "Administrator", all: true);
        var dup = await admin.PostAsJsonAsync("/api/v1/fleet/assets", new { bankCode = "BANKA", regionCode = "North", assetTag = "ATM-0002", vendor = "Ncr", model = "M", serialNumber = "sn1" });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        var asset = await Json(await admin.GetAsync($"/api/v1/fleet/assets/{id}"));
        var v = asset.GetProperty("version").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await Patch(admin, $"/api/v1/fleet/assets/{id}", new { expectedVersion = v, notes = "lobby" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Patch(admin, $"/api/v1/fleet/assets/{id}", new { expectedVersion = v, notes = "again" })).StatusCode);
    }

    [Fact]
    public async Task Moves_that_need_a_second_approver_are_refused_by_the_api()
    {
        using var f = Create();
        var id = await Seed(f);
        var admin = As(f, "root", "Administrator", all: true);
        var v = (await Json(await admin.GetAsync($"/api/v1/fleet/assets/{id}"))).GetProperty("version").GetInt64();
        foreach (var to in new[] { "Decommissioning", "Decommissioned", "Disposed", "Lost" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"/api/v1/fleet/assets/{id}/state", new { to, expectedVersion = v, reason = "x" })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/v1/fleet/assets/{id}/state", new { to = "Received", expectedVersion = v })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/v1/fleet/assets/{id}/state", new { to = "Nonsense", expectedVersion = v })).StatusCode);
    }

    [Fact]
    public async Task History_lists_the_registration_and_later_moves()
    {
        using var f = Create();
        var id = await Seed(f);
        var admin = As(f, "root", "Administrator", all: true);
        var v = (await Json(await admin.GetAsync($"/api/v1/fleet/assets/{id}"))).GetProperty("version").GetInt64();
        await admin.PostAsJsonAsync($"/api/v1/fleet/assets/{id}/state", new { to = "Received", expectedVersion = v });
        var h = await Json(await admin.GetAsync($"/api/v1/fleet/assets/{id}/history"));
        Assert.Equal(2, h.GetProperty("states").GetArrayLength());
    }

    [Fact]
    public async Task Reconciliation_needs_all_bank_scope()
    {
        using var f = Create();
        await Seed(f);
        var bankUser = As(f, "sam", "Supervisor", banks: ["BANKA"], regions: ["North"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await bankUser.GetAsync("/api/v1/fleet/reconciliation")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "olly", "Operator", all: true).GetAsync("/api/v1/fleet/reconciliation")).StatusCode);
    }
}
