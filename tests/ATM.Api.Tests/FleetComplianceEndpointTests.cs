using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.Compliance;
using Atm360.Inventory;
using Atm360.Provisioning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetComplianceEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool enabled = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", "true");
        b.UseSetting("FleetManagement:Compliance:Enabled", enabled.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.RemoveAll<IComplianceStore>();
            s.RemoveAll<IVendorStore>();
            s.RemoveAll<IComplianceSource>();
            s.RemoveAll<ComplianceOptions>();
            s.RemoveAll<ComplianceService>();
            s.RemoveAll<VendorService>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<IComplianceStore, InMemoryComplianceStore>();
            s.AddSingleton<IVendorStore, InMemoryVendorStore>();
            s.AddSingleton(new ComplianceOptions { Enabled = enabled });
            s.AddSingleton<IComplianceSource>(sp => new FleetComplianceSource(sp.GetRequiredService<AssetService>(), sp.GetRequiredService<InventoryService>(), null, null, null, sp.GetRequiredService<IVendorStore>(), sp.GetRequiredService<TimeProvider>()));
            s.AddSingleton<ComplianceService>();
            s.AddSingleton<VendorService>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role) => f.CreateClient().WithToken(ApiFactory.Token(user, [role], null, null, true));

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<Guid> AddAsset(WebApplicationFactory<Program> f, string bank = "BANKA", string tag = "ATM-0001", string? terminal = null)
    {
        var now = DateTimeOffset.UtcNow;
        var a = new Asset { Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = tag, Vendor = FleetVendor.Ncr, Model = "SelfServ 84", SerialNumber = "S" + tag, TerminalId = terminal, CreatedUtc = now, CreatedBy = "t", ModifiedUtc = now, State = AssetState.Active };
        await f.Services.GetRequiredService<IAssetStore>().AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, now, "t", null, null, null), CancellationToken.None);
        return a.Id;
    }

    [Fact]
    public async Task Endpoints_do_not_exist_unless_enabled()
    {
        using var f = Create(enabled: false);
        var admin = As(f, "root", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/compliance/controls")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/fleet/vendors")).StatusCode);
    }

    [Fact]
    public async Task The_report_names_failing_assets_and_a_second_person_can_waive_a_failure()
    {
        using var f = Create();
        var id = await AddAsset(f);   // Active without a terminal id
        var alice = As(f, "alice", "Administrator");
        var bob = As(f, "bob", "Administrator");

        Assert.Equal(HttpStatusCode.OK, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/compliance/controls")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/compliance/report")).StatusCode);

        var report = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/compliance/report"));
        Assert.Equal(1, report.GetProperty("assetsChecked").GetInt32());
        Assert.Contains(report.GetProperty("findings").EnumerateArray(), x => x.GetProperty("controlId").GetString() == "ASSET-001" && x.GetProperty("severity").GetString() == "Major");

        var ex = await Json(await alice.PostAsJsonAsync("/api/v1/fleet/compliance/exceptions", new { controlId = "ASSET-001", assetId = id, reason = "Awaiting terminal id", expiresUtc = DateTimeOffset.UtcNow.AddDays(30) }));
        var exId = ex.GetProperty("id").GetGuid();
        Assert.Equal("Pending", ex.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/fleet/compliance/exceptions/{exId}/decide", new { approve = true, expectedRevision = ex.GetProperty("revision").GetInt64() })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync("/api/v1/fleet/compliance/exceptions", new { controlId = "ASSET-001", assetId = id, reason = "again", expiresUtc = DateTimeOffset.UtcNow.AddDays(30) })).StatusCode);

        var approved = await Json(await bob.PostAsJsonAsync($"/api/v1/fleet/compliance/exceptions/{exId}/decide", new { approve = true, expectedRevision = ex.GetProperty("revision").GetInt64() }));
        Assert.Equal("Approved", approved.GetProperty("state").GetString());
        Assert.Equal("bob", approved.GetProperty("decidedBy").GetString());

        var waived = await Json(await As(f, "viv", "Viewer").GetAsync($"/api/v1/fleet/compliance/assets/{id}"));
        Assert.DoesNotContain(waived.GetProperty("findings").EnumerateArray(), x => x.GetProperty("controlId").GetString() == "ASSET-001");   // inventory is still missing, so INV-001 remains
        Assert.Single(waived.GetProperty("waived").EnumerateArray());

        var after = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/compliance/report"));
        Assert.DoesNotContain(after.GetProperty("findings").EnumerateArray(), x => x.GetProperty("controlId").GetString() == "ASSET-001");

        var revoked = await Json(await bob.PostAsJsonAsync($"/api/v1/fleet/compliance/exceptions/{exId}/revoke", new { reason = "fixed", expectedRevision = approved.GetProperty("revision").GetInt64() }));
        Assert.Equal("Revoked", revoked.GetProperty("state").GetString());
        var list = await Json(await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/compliance/exceptions?state=Revoked"));
        Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/compliance/exceptions?state=Nope")).StatusCode);
    }

    [Fact]
    public async Task Writes_need_administrator_and_bank_scope_limits_what_is_seen()
    {
        using var f = Create();
        var a = await AddAsset(f, "BANKA", "ATM-0001");
        var b = await AddAsset(f, "BANKB", "ATM-0002");
        var body = new { controlId = "ASSET-001", assetId = a, reason = "r", expiresUtc = DateTimeOffset.UtcNow.AddDays(10) };
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sue", "Supervisor").PostAsJsonAsync("/api/v1/fleet/compliance/exceptions", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sue", "Supervisor").PostAsync("/api/v1/fleet/compliance/snapshots", null)).StatusCode);

        var bankA = f.CreateClient().WithToken(ApiFactory.Token("ann", ["Supervisor"], ["North"], null, false, ["BANKA"]));
        var report = await Json(await bankA.GetAsync("/api/v1/fleet/compliance/report"));
        Assert.Equal(1, report.GetProperty("assetsChecked").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await bankA.GetAsync($"/api/v1/fleet/compliance/assets/{b}")).StatusCode);
    }

    [Fact]
    public async Task Snapshots_are_taken_by_an_administrator_and_listed()
    {
        using var f = Create();
        await AddAsset(f, "BANKA", "ATM-0001");
        await AddAsset(f, "BANKB", "ATM-0002");
        var taken = await Json(await As(f, "alice", "Administrator").PostAsync("/api/v1/fleet/compliance/snapshots", null));
        Assert.Equal(2, taken.GetArrayLength());
        Assert.All(taken.EnumerateArray(), s => Assert.Equal("alice", s.GetProperty("takenBy").GetString()));
        var list = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/compliance/snapshots?bank=BANKA"));
        Assert.Equal(1, list.GetArrayLength());
        Assert.True(list[0].GetProperty("controls").GetArrayLength() >= 4);
    }

    [Fact]
    public async Task Vendor_details_model_dates_and_contracts_work_end_to_end()
    {
        using var f = Create();
        var alice = As(f, "alice", "Administrator");
        var vendors = await Json(await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/vendors"));
        Assert.Equal(6, vendors.GetArrayLength());

        var saved = await Json(await alice.PutAsJsonAsync("/api/v1/fleet/vendors/Ncr", new { displayName = "NCR Voyix", supportContact = "desk@vendor.example", supportUrl = "https://support.example", expectedRevision = 0 }));
        Assert.Equal(1, saved.GetProperty("revision").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsJsonAsync("/api/v1/fleet/vendors/Ncr", new { displayName = "NCR", supportUrl = "http://plain.example", expectedRevision = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsJsonAsync("/api/v1/fleet/vendors/Nobody", new { displayName = "X", expectedRevision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sue", "Supervisor").PutAsJsonAsync("/api/v1/fleet/vendors/Ncr", new { displayName = "NCR", expectedRevision = 1 })).StatusCode);

        var model = await alice.PostAsJsonAsync("/api/v1/fleet/vendors/models", new { vendor = "Ncr", modelPattern = "SelfServ*", endOfSupportUtc = DateTimeOffset.UtcNow.AddDays(-1) });
        Assert.Equal(HttpStatusCode.Created, model.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync("/api/v1/fleet/vendors/models", new { vendor = "Ncr", modelPattern = "selfserv*", endOfSupportUtc = DateTimeOffset.UtcNow.AddDays(10) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/v1/fleet/vendors/models", new { vendor = "Ncr", modelPattern = "X*" })).StatusCode);

        var contract = await alice.PostAsJsonAsync("/api/v1/fleet/vendors/contracts", new { vendor = "Ncr", bankCode = "BANKA", contractRef = "C-1", startUtc = DateTimeOffset.UtcNow.AddDays(-5), endUtc = DateTimeOffset.UtcNow.AddDays(40) });
        Assert.Equal(HttpStatusCode.Created, contract.StatusCode);
        var c = await Json(contract);
        Assert.True(c.GetProperty("active").GetBoolean());
        var cancelled = await Json(await alice.PostAsJsonAsync($"/api/v1/fleet/vendors/contracts/{c.GetProperty("id").GetGuid()}/cancel", new { expectedRevision = c.GetProperty("revision").GetInt64() }));
        Assert.False(cancelled.GetProperty("active").GetBoolean());

        await AddAsset(f);
        var report = await Json(await As(f, "sue", "Supervisor").GetAsync("/api/v1/fleet/vendors/report"));
        var ncr = report.EnumerateArray().Single(x => x.GetProperty("vendor").GetString() == "Ncr");
        Assert.Equal(1, ncr.GetProperty("endOfSupport").GetInt32());
        Assert.Equal(0, ncr.GetProperty("activeContracts").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "viv", "Viewer").GetAsync("/api/v1/fleet/vendors/report")).StatusCode);
    }
}
