using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.FleetReporting;
using Atm360.Inventory;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetReportEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool enabled = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", "true");
        b.UseSetting("FleetManagement:Reporting:Enabled", enabled.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.RemoveAll<IReportStore>();
            s.RemoveAll<IReportProvider>();
            s.RemoveAll<ReportingOptions>();
            s.RemoveAll<ReportService>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<IReportStore, InMemoryReportStore>();
            s.AddSingleton(new ReportingOptions { Enabled = enabled });
            s.AddSingleton<IReportProvider>(sp => new AssetRegisterReport(sp.GetRequiredService<AssetService>(), sp.GetRequiredService<TimeProvider>()));
            s.AddSingleton<ReportService>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, string[]? banks = null)
    {
        string[]? regions = banks is null ? null : new[] { "North" };
        return f.CreateClient().WithToken(ApiFactory.Token(user, [role], regions, null, banks is null, banks));
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task AddAsset(WebApplicationFactory<Program> f, string bank, string tag, string notes = "")
    {
        var now = DateTimeOffset.UtcNow;
        var a = new Asset { Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = tag, Vendor = FleetVendor.Ncr, Model = "SelfServ 84", SerialNumber = "S" + tag, Notes = notes, CreatedUtc = now, CreatedBy = "t", ModifiedUtc = now, State = AssetState.Active };
        await f.Services.GetRequiredService<IAssetStore>().AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, now, "t", null, null, null), CancellationToken.None);
    }

    [Fact]
    public async Task Endpoints_do_not_exist_unless_enabled()
    {
        using var f = Create(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "root", "Administrator").GetAsync("/api/v1/fleet/reports")).StatusCode);
    }

    [Fact]
    public async Task The_catalogue_lists_reports_and_a_supervisor_runs_one_as_csv_or_json_within_scope()
    {
        using var f = Create();
        await AddAsset(f, "BANKA", "ATM-0001");
        await AddAsset(f, "BANKB", "ATM-0002");
        var cat = await Json(await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/reports"));
        Assert.Equal("asset-register", cat[0].GetProperty("id").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "viv", "Viewer").PostAsJsonAsync("/api/v1/fleet/reports/asset-register/run", new { })).StatusCode);

        var csv = await As(f, "sue", "Supervisor").PostAsJsonAsync("/api/v1/fleet/reports/asset-register/run", new { });
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.StartsWith("text/csv", csv.Content.Headers.ContentType!.MediaType);
        var text = await csv.Content.ReadAsStringAsync();
        Assert.Contains("ATM-0001", text);
        Assert.Contains("ATM-0002", text);

        var one = await Json(await As(f, "ann", "Supervisor", ["BANKA"]).PostAsJsonAsync("/api/v1/fleet/reports/asset-register/run", new { format = "Json" }));
        Assert.Equal(1, one.GetProperty("rows").GetArrayLength());
        Assert.Equal("ATM-0001", one.GetProperty("rows")[0].GetProperty("AssetTag").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "ann", "Supervisor", ["BANKA"]).PostAsJsonAsync("/api/v1/fleet/reports/asset-register/run", new { bank = "BANKB" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "sue", "Supervisor").PostAsJsonAsync("/api/v1/fleet/reports/nope/run", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await As(f, "sue", "Supervisor").PostAsJsonAsync("/api/v1/fleet/reports/asset-register/run", new { format = "Pdf" })).StatusCode);
    }

    [Fact]
    public async Task Cells_that_look_like_formulas_are_defused_in_csv()
    {
        using var f = Create();
        await AddAsset(f, "BANKA", "=HYPERLINK(1)");
        var text = await (await As(f, "sue", "Supervisor").PostAsJsonAsync("/api/v1/fleet/reports/asset-register/run", new { })).Content.ReadAsStringAsync();
        Assert.Contains("\"'=HYPERLINK(1)\"", text);
    }

    [Fact]
    public async Task Schedules_are_created_by_an_administrator_within_scope_and_run_history_is_listed()
    {
        using var f = Create();
        await AddAsset(f, "BANKA", "ATM-0001");
        var alice = As(f, "alice", "Administrator");
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sue", "Supervisor").PostAsJsonAsync("/api/v1/fleet/reports/schedules", new { reportId = "asset-register", name = "Daily", everyHours = 24 })).StatusCode);
        var created = await alice.PostAsJsonAsync("/api/v1/fleet/reports/schedules", new { reportId = "asset-register", name = "Daily A", bank = "BANKA", everyHours = 24 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var sched = await Json(created);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync("/api/v1/fleet/reports/schedules", new { reportId = "asset-register", name = "daily a", bank = "BANKA", everyHours = 24 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/v1/fleet/reports/schedules", new { reportId = "asset-register", name = "Bad", bank = "BANKA", everyHours = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "ann", "Administrator", ["BANKA"]).PostAsJsonAsync("/api/v1/fleet/reports/schedules", new { reportId = "asset-register", name = "All banks", everyHours = 24 })).StatusCode);

        var off = await Json(await alice.PostAsJsonAsync($"/api/v1/fleet/reports/schedules/{sched.GetProperty("id").GetGuid()}/disable", new { expectedRevision = sched.GetProperty("revision").GetInt64() }));
        Assert.False(off.GetProperty("enabled").GetBoolean());

        var service = f.Services.GetRequiredService<ReportService>();
        await service.RunAsync(new ReportRequest("asset-register", null, null, null), ReportFormat.Csv, "sue", FleetScope.All, CancellationToken.None);
        var runs = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/reports/runs"));
        Assert.Equal(1, runs.GetProperty("items").GetArrayLength());
        Assert.False(runs.GetProperty("items")[0].GetProperty("hasContent").GetBoolean());
        var id = runs.GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "sue", "Supervisor").GetAsync($"/api/v1/fleet/reports/runs/{id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/reports/runs")).StatusCode);
        Assert.Equal(1, (await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/reports/schedules"))).GetProperty("items").GetArrayLength());
    }
}
