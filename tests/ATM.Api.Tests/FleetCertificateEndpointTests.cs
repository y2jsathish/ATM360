using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Atm360.Inventory;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class FleetCertificateEndpointTests
{
    private static WebApplicationFactory<Program> Create(bool certificates = true) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("FleetManagement:Enabled", "true");
        b.UseSetting("FleetManagement:Certificates:Enabled", certificates.ToString());
        b.ConfigureServices(s =>
        {
            s.RemoveAll<IAssetStore>();
            s.RemoveAll<ILocationStore>();
            s.RemoveAll<IInventoryStore>();
            s.RemoveAll<ICertificateStore>();
            s.RemoveAll<CertificateOptions>();
            s.RemoveAll<CertificateService>();
            s.AddSingleton<IAssetStore, InMemoryAssetStore>();
            s.AddSingleton<ILocationStore, InMemoryLocationStore>();
            s.AddSingleton<IInventoryStore, InMemoryInventoryStore>();
            s.AddSingleton<ICertificateStore, InMemoryCertificateStore>();
            s.AddSingleton(new CertificateOptions { Enabled = certificates });
            s.AddSingleton<CertificateService>();
        });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, bool all = true) =>
        f.CreateClient().WithToken(ApiFactory.Token(user, [role], null, null, all));

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task AddAsset(WebApplicationFactory<Program> f, string terminal)
    {
        var now = DateTimeOffset.UtcNow;
        var a = new Asset { Id = Guid.NewGuid(), BankCode = "BANKA", RegionCode = "North", AssetTag = "ATM-0001", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "SN1", TerminalId = terminal, CreatedUtc = now, CreatedBy = "t", ModifiedUtc = now, State = AssetState.Active };
        await f.Services.GetRequiredService<IAssetStore>().AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, now, "t", null, null, null), CancellationToken.None);
    }

    private static object Cert(string thumbprint, string terminal = "ATM001", int days = 365, string subject = "CN=ATM001") => new
    {
        purpose = "AgentClientAuth", terminalId = terminal, thumbprint, subject, issuer = "CN=Bank CA", serialNumber = "0A1B", notBeforeUtc = DateTimeOffset.UtcNow.AddDays(-1), notAfterUtc = DateTimeOffset.UtcNow.AddDays(days),
        keyAlgorithm = "RSA", keySizeBits = 2048, source = "CA export",
    };

    [Fact]
    public async Task Certificate_endpoints_do_not_exist_unless_enabled()
    {
        using var f = Create(certificates: false);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "root", "Administrator").GetAsync("/api/v1/fleet/certificates")).StatusCode);
    }

    [Fact]
    public async Task Record_list_assess_revoke_and_the_advisory_list()
    {
        using var f = Create();
        await AddAsset(f, "ATM001");
        var admin = As(f, "alice", "Administrator");
        var created = await admin.PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('A', 40), days: 30));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var c = await Json(created);
        Assert.Equal("RenewSoon", c.GetProperty("health").GetString());
        Assert.Equal("BANKA", c.GetProperty("bankCode").GetString());
        var id = c.GetProperty("id").GetGuid();

        var list = await Json(await admin.GetAsync("/api/v1/fleet/certificates?purpose=AgentClientAuth"));
        Assert.Single(list.GetProperty("items").EnumerateArray());

        var sup = As(f, "sam", "Supervisor");
        Assert.Single((await Json(await sup.GetAsync("/api/v1/fleet/certificates/renewals-due"))).EnumerateArray());
        Assert.Equal(1, (await Json(await sup.GetAsync("/api/v1/fleet/certificates/report"))).GetProperty("total").GetInt32());

        var revoked = await admin.PostAsJsonAsync($"/api/v1/fleet/certificates/{id}/revoke", new { reason = "exposed", expectedRevision = c.GetProperty("revision").GetInt64() });
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal("Revoked", (await Json(revoked)).GetProperty("health").GetString());
        Assert.Single((await Json(await sup.GetAsync("/api/v1/fleet/certificates/revoked-thumbprints"))).GetProperty("thumbprints").EnumerateArray());
    }

    [Fact]
    public async Task Writes_need_an_administrator_and_reports_need_a_supervisor()
    {
        using var f = Create();
        await AddAsset(f, "ATM001");
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "sam", "Supervisor").PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('B', 40)))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "vic", "Viewer").GetAsync("/api/v1/fleet/certificates/report")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(f, "vic", "Viewer").GetAsync("/api/v1/fleet/certificates")).StatusCode);
    }

    [Fact]
    public async Task Key_material_and_bad_input_are_refused()
    {
        using var f = Create();
        await AddAsset(f, "ATM001");
        var admin = As(f, "alice", "Administrator");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('C', 40), subject: "-----BEGIN PRIVATE KEY-----"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/fleet/certificates", Cert("not-hex"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('D', 40), terminal: "NOPE"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/fleet/certificates?state=bogus")).StatusCode);
    }

    [Fact]
    public async Task Renewal_is_tracked_and_completes_when_the_replacement_is_recorded()
    {
        using var f = Create();
        await AddAsset(f, "ATM001");
        var admin = As(f, "alice", "Administrator");
        var old = await Json(await admin.PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('A', 40), days: 20)));
        var renewal = await admin.PostAsJsonAsync($"/api/v1/fleet/certificates/{old.GetProperty("id").GetGuid()}/renewals", new { note = "ticket 1" });
        Assert.Equal(HttpStatusCode.Created, renewal.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/v1/fleet/certificates/{old.GetProperty("id").GetGuid()}/renewals", new { note = "again" })).StatusCode);

        await admin.PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('B', 40), days: 400));
        var done = await Json(await As(f, "sam", "Supervisor").GetAsync("/api/v1/fleet/certificates/renewals?state=Completed"));
        Assert.Equal(new string('B', 40), Assert.Single(done.EnumerateArray()).GetProperty("replacementThumbprint").GetString());
    }

    [Fact]
    public async Task A_caller_outside_the_scope_cannot_see_the_certificate()
    {
        using var f = Create();
        await AddAsset(f, "ATM001");
        var created = await Json(await As(f, "alice", "Administrator").PostAsJsonAsync("/api/v1/fleet/certificates", Cert(new string('A', 40))));
        var scoped = f.CreateClient().WithToken(ApiFactory.Token("viv", ["Viewer"], ["South"], null, false));
        Assert.Equal(HttpStatusCode.NotFound, (await scoped.GetAsync($"/api/v1/fleet/certificates/{created.GetProperty("id").GetGuid()}")).StatusCode);
    }
}
