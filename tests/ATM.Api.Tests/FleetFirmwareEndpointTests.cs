using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetFirmwareEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool firmware = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", "true");
        b.UseSetting("FleetManagement:Firmware:Enabled", firmware.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.RemoveAll<IFirmwareStore>();
            s.RemoveAll<IBaselineStore>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<IFirmwareStore, InMemoryFirmwareStore>();
            s.AddSingleton<IBaselineStore, InMemoryBaselineStore>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, bool all = true) =>
        f.CreateClient().WithToken(ApiFactory.Token(user, [role], null, null, all));

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static object Firmware(string version = "2.0") => new { vendor = "Ncr", @class = "ReceiptPrinter", manufacturer = "Maker", modelPattern = "SelfServ*", firmwareVersion = version, sha256 = new string('a', 64), sizeBytes = 2048, storageRef = "vault://fw/p/" + version };

    [Fact]
    public async Task Firmware_endpoints_do_not_exist_unless_firmware_is_enabled()
    {
        using var f = Create(firmware: false);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "root", "Administrator").GetAsync("/api/v1/fleet/firmware")).StatusCode);
    }

    [Fact]
    public async Task A_release_is_approved_by_someone_else_and_the_approver_is_the_authenticated_caller()
    {
        using var f = Create();
        var alice = As(f, "alice", "Administrator");
        var created = await alice.PostAsJsonAsync("/api/v1/fleet/firmware", Firmware());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await Json(created);
        var id = body.GetProperty("id").GetGuid();
        var rev = body.GetProperty("revision").GetInt64();

        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/fleet/firmware/{id}/approve", new { expectedRevision = rev })).StatusCode);
        var ok = await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/firmware/{id}/approve", new { expectedRevision = rev });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("bob", (await Json(ok)).GetProperty("approvedBy").GetString());
        // the release is already Approved, and the state check comes before the revision check, so this is refused as not allowed
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "carol", "Administrator").PostAsJsonAsync($"/api/v1/fleet/firmware/{id}/approve", new { expectedRevision = rev })).StatusCode);
    }

    [Fact]
    public async Task Only_administrators_change_the_catalogue_and_bad_input_is_a_400()
    {
        using var f = Create();
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sam", "Supervisor").PostAsJsonAsync("/api/v1/fleet/firmware", Firmware())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await As(f, "root", "Administrator").PostAsJsonAsync("/api/v1/fleet/firmware", new { vendor = "Ncr", @class = "ReceiptPrinter", modelPattern = "x", firmwareVersion = "1", sha256 = "nothex", sizeBytes = 1, storageRef = "r" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await As(f, "root", "Administrator").PostAsJsonAsync("/api/v1/fleet/firmware", new { vendor = "Nobody", @class = "ReceiptPrinter" })).StatusCode);
    }

    [Fact]
    public async Task Baseline_flow_and_drift_for_an_asset()
    {
        using var f = Create();
        var admin = As(f, "alice", "Administrator");
        await admin.PostAsJsonAsync("/api/v1/fleet/banks", new { code = "BANKA", name = "A" });
        await admin.PostAsJsonAsync("/api/v1/fleet/banks/BANKA/regions", new { code = "North", name = "North" });
        var asset = await Json(await admin.PostAsJsonAsync("/api/v1/fleet/assets", new { bankCode = "BANKA", regionCode = "North", assetTag = "ATM-0001", vendor = "Ncr", model = "SelfServ 84", serialNumber = "SN1" }));
        var assetId = asset.GetProperty("id").GetGuid();
        await f.Services.GetRequiredService<InventoryService>().IngestAsync(new InventoryReport(assetId, DateTimeOffset.UtcNow, [], [new ReportedSoftware(SoftwareKind.Bios, "BIOS AMI", "2.1")]), CancellationToken.None);

        var created = await admin.PostAsJsonAsync("/api/v1/fleet/baselines", new
        {
            name = "Standard",
            scope = new { vendor = "Ncr" },
            rules = new[] { new { kind = "SoftwareVersion", subject = "Bios|BIOS AMI", op = "AtLeast", expected = "2.5", severity = "Major" } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var b = await Json(created);
        var bid = b.GetProperty("id").GetGuid();
        var rev = b.GetProperty("revision").GetInt64();

        // Draft baselines do not apply.
        Assert.Empty((await Json(await admin.GetAsync($"/api/v1/fleet/assets/{assetId}/drift"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"/api/v1/fleet/baselines/{bid}/approve", new { expectedRevision = rev })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(f, "bob", "Administrator").PostAsJsonAsync($"/api/v1/fleet/baselines/{bid}/approve", new { expectedRevision = rev })).StatusCode);

        var drift = await Json(await admin.GetAsync($"/api/v1/fleet/assets/{assetId}/drift"));
        var one = Assert.Single(drift.EnumerateArray());
        Assert.Equal("Drifted", one.GetProperty("status").GetString());
        Assert.Equal("2.1", one.GetProperty("actual").GetString());

        var fleet = await Json(await As(f, "sam", "Supervisor").GetAsync("/api/v1/fleet/drift"));
        Assert.Equal(1, fleet.GetProperty("assetsDrifted").GetInt32());
    }

    [Fact]
    public async Task Invalid_baseline_rules_are_a_400()
    {
        using var f = Create();
        var r = await As(f, "alice", "Administrator").PostAsJsonAsync("/api/v1/fleet/baselines", new { name = "Bad", rules = new[] { new { kind = "SoftwareVersion", subject = "Nope|X", op = "AtLeast", expected = "1" } } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Advice_is_for_supervisors()
    {
        using var f = Create();
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "vera", "Viewer").GetAsync("/api/v1/fleet/firmware/advice")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(f, "sam", "Supervisor").GetAsync("/api/v1/fleet/firmware/advice")).StatusCode);
    }
}
