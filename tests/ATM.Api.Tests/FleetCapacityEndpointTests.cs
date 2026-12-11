using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.CapacityPlanning;
using Atm360.Compliance;
using Atm360.Inventory;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetCapacityEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool enabled = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", "true");
        b.UseSetting("FleetManagement:Capacity:Enabled", enabled.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.RemoveAll<IVendorStore>();
            s.RemoveAll<IFleetStatusSource>();
            s.RemoveAll<ICapacityStore>();
            s.RemoveAll<CapacityOptions>();
            s.RemoveAll<FleetHealthService>();
            s.RemoveAll<CapacityService>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<IVendorStore, InMemoryVendorStore>();
            s.AddSingleton<IFleetStatusSource, InMemoryFleetStatusSource>();
            s.AddSingleton<ICapacityStore, InMemoryCapacityStore>();
            s.AddSingleton(new CapacityOptions { Enabled = enabled });
            s.AddSingleton<FleetHealthService>();
            s.AddSingleton<CapacityService>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, string[]? banks = null)
    {
        string[]? regions = banks is null ? null : new[] { "North" };
        return f.CreateClient().WithToken(ApiFactory.Token(user, [role], regions, null, banks is null, banks));
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task AddAsset(WebApplicationFactory<Program> f, string bank, string terminal, DateTimeOffset commissioned)
    {
        var now = DateTimeOffset.UtcNow;
        var a = new Asset { Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = "TAG-" + terminal, Vendor = FleetVendor.Ncr, Model = "SelfServ 84", SerialNumber = "S" + terminal, TerminalId = terminal, CommissionedUtc = commissioned, CreatedUtc = now, CreatedBy = "t", ModifiedUtc = now, State = AssetState.Active };
        await f.Services.GetRequiredService<IAssetStore>().AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, now, "t", null, null, null), CancellationToken.None);
    }

    [Fact]
    public async Task Endpoints_do_not_exist_unless_enabled()
    {
        using var f = Create(enabled: false);
        var admin = As(f, "root", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/capacity/plans")).StatusCode);
    }

    [Fact]
    public async Task Health_joins_the_stored_status_to_assets_and_respects_scope()
    {
        using var f = Create();
        await AddAsset(f, "BANKA", "A1", DateTimeOffset.UtcNow.AddYears(-1));
        await AddAsset(f, "BANKB", "B1", DateTimeOffset.UtcNow.AddYears(-1));
        var status = (InMemoryFleetStatusSource)f.Services.GetRequiredService<IFleetStatusSource>();
        status.Items.Add(new TerminalStatus("A1", LiveConnectivity.Connected, LiveOperational.InService, DateTimeOffset.UtcNow.AddHours(-1)));
        status.Items.Add(new TerminalStatus("B1", LiveConnectivity.Disconnected, LiveOperational.Unknown, DateTimeOffset.UtcNow.AddHours(-5)));

        var all = await Json(await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/health"));
        Assert.Equal(2, all.GetProperty("total").GetProperty("assets").GetInt32());
        Assert.Equal(50.0, all.GetProperty("total").GetProperty("availability").GetDouble());
        Assert.Equal("B1", all.GetProperty("longestOutages")[0].GetProperty("terminalId").GetString());
        Assert.Equal(2, all.GetProperty("byBank").GetArrayLength());

        var one = await Json(await As(f, "ann", "Viewer", ["BANKA"]).GetAsync("/api/v1/fleet/health"));
        Assert.Equal(1, one.GetProperty("total").GetProperty("assets").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/health?vendor=Nobody")).StatusCode);
    }

    [Fact]
    public async Task Snapshots_need_administrator_to_take_and_supervisor_to_read()
    {
        using var f = Create();
        await AddAsset(f, "BANKA", "A1", DateTimeOffset.UtcNow.AddYears(-1));
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sue", "Supervisor").PostAsync("/api/v1/fleet/health/snapshots", null)).StatusCode);
        var taken = await Json(await As(f, "alice", "Administrator").PostAsync("/api/v1/fleet/health/snapshots", null));
        Assert.Equal("alice", taken[0].GetProperty("takenBy").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/health/snapshots")).StatusCode);
        Assert.Equal(1, (await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/health/snapshots?bank=BANKA"))).GetArrayLength());
    }

    [Fact]
    public async Task Refresh_forecast_compares_what_falls_due_with_the_plan()
    {
        using var f = Create();
        var year = DateTimeOffset.UtcNow.Year;
        await AddAsset(f, "BANKA", "A1", DateTimeOffset.UtcNow.AddYears(-8));   // overdue
        var alice = As(f, "alice", "Administrator");
        var created = await alice.PostAsJsonAsync("/api/v1/fleet/capacity/plans", new { bankCode = "BANKA", year = year + 1, quarter = 2, units = 25, note = "Budget" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var plan = await Json(created);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync("/api/v1/fleet/capacity/plans", new { bankCode = "BANKA", year = year + 1, quarter = 2, units = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/v1/fleet/capacity/plans", new { bankCode = "BANKA", year = year + 1, quarter = 9, units = 1 })).StatusCode);
        var updated = await Json(await alice.PutAsJsonAsync($"/api/v1/fleet/capacity/plans/{plan.GetProperty("id").GetGuid()}", new { bankCode = "BANKA", year = year + 1, quarter = 2, units = 30, expectedRevision = plan.GetProperty("revision").GetInt64() }));
        Assert.Equal(30, updated.GetProperty("units").GetInt32());

        var forecast = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/capacity/refresh"));
        Assert.Equal(1, forecast.GetProperty("overdue").GetInt32());
        Assert.Contains(forecast.GetProperty("rows").EnumerateArray(), r => r.GetProperty("period").GetString() == "Overdue" && r.GetProperty("due").GetInt32() == 1);
        Assert.Contains(forecast.GetProperty("rows").EnumerateArray(), r => r.GetProperty("planned").GetInt32() == 30 && r.GetProperty("gap").GetInt32() == -30);

        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/capacity/refresh")).StatusCode);
        var growth = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/capacity/growth"));
        Assert.Equal(1, growth.GetProperty("currentAssets").GetInt32());
        Assert.Equal(12, growth.GetProperty("projection").GetArrayLength());
        Assert.Equal(1, (await Json(await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/capacity/plans"))).GetArrayLength());
    }
}
