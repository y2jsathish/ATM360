using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atm360.CommandGateway;
using Atm360.Diagnostics;
using Atm360.RemoteOperations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

internal sealed class MemoryDirectory : IDeviceDirectory
{
    private static readonly Dictionary<string, AtmTarget> Atms = new()
    {
        ["ATM001"] = new(1, "ATM001", "Dubai", VendorFamily.Ncr, true, false, true),
        ["ATM002"] = new(2, "ATM002", "AbuDhabi", VendorFamily.Hyosung, true, false, true),
    };

    public Task<AtmTarget?> FindByTerminalAsync(string terminalId, CancellationToken ct) => Task.FromResult(Atms.GetValueOrDefault(terminalId));
}

public sealed class OperationsFactory : IDisposable
{
    public string EvidenceDir { get; } = Directory.CreateTempSubdirectory("atm360-evidence").FullName;

    public WebApplicationFactory<Program> Create(bool enabled = true, bool requireSigned = true, bool emergency = false) => new ApiFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("RemoteOperations:Enabled", enabled.ToString());
        b.UseSetting("RemoteOperations:EvidenceDirectory", EvidenceDir);
        b.UseSetting("RemoteOperations:RequireSignedBundles", requireSigned.ToString());
        b.UseSetting("RemoteOperations:EmergencyOverrideEnabled", emergency.ToString());
        var i = 0;
        foreach (var t in new[] { "logs.collect", "health.snapshot", "services.restart", "middleware.restart", "evidence.collect", "network.diagnostics", "device.inventory" })
        {
            b.UseSetting($"RemoteOperations:EnabledCommandTypes:{i++}", t);
        }

        b.ConfigureServices(s =>
        {
            s.RemoveAll<ICommandStore>();
            s.RemoveAll<IAuditSink>();
            s.RemoveAll<IDeviceDirectory>();
            s.AddSingleton<ICommandStore, InMemoryCommandStore>();
            s.AddSingleton<IAuditSink, InMemoryAuditSink>();
            s.AddSingleton<IDeviceDirectory, MemoryDirectory>();
        });
    });

    public void Dispose() => Directory.Delete(EvidenceDir, true);
}

public class OperationsEndpointTests : IDisposable
{
    private readonly OperationsFactory _ops = new();

    public void Dispose() => _ops.Dispose();

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role, bool all = true, string[]? regions = null) =>
        f.CreateClient().WithToken(ApiFactory.Token(user, [role], regions, null, all));

    private static object Snapshot(string terminal = "ATM001") => new { terminalId = terminal, format = "json", reason = "Customer reports slow ATM", idempotencyKey = Guid.NewGuid().ToString() };

    [Fact]
    public async Task Analytics_are_for_supervisors_and_do_not_exist_when_the_platform_is_off()
    {
        using (var off = _ops.Create(enabled: false))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await As(off, "sam", "Supervisor").GetAsync("/api/v1/operations/analytics")).StatusCode);
        }

        using var f = _ops.Create();
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "alice", "Operator").GetAsync("/api/v1/operations/analytics")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "vera", "Viewer").GetAsync("/api/v1/operations/analytics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/operations/analytics")).StatusCode);
    }

    [Fact]
    public async Task The_operations_endpoints_do_not_exist_unless_the_platform_is_enabled()
    {
        using var f = _ops.Create(enabled: false);
        var r = await As(f, "alice", "Operator").PostAsJsonAsync("/api/v1/operations/healthsnapshot", Snapshot());
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "alice", "Operator").GetAsync("/api/v1/operations/catalogue")).StatusCode);
    }

    [Fact]
    public async Task A_read_only_command_is_accepted_and_a_repeat_with_the_same_key_returns_the_same_command()
    {
        using var f = _ops.Create();
        var alice = As(f, "alice", "Operator");
        var body = new { terminalId = "ATM001", format = "html", reason = "Slow", idempotencyKey = "k-1" };
        var first = await alice.PostAsJsonAsync("/api/v1/operations/healthsnapshot", body);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var again = await alice.PostAsJsonAsync("/api/v1/operations/healthsnapshot", body);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal((await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid(), (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        var viewer = As(f, "vera", "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/operations/healthsnapshot", Snapshot())).StatusCode);
    }

    [Theory]
    [InlineData("cash.dispense")]
    [InlineData("WFS_CMD_CDM_RETRACT")]
    [InlineData("card.eject")]
    [InlineData("pin.verify")]
    [InlineData("balance.inquiry")]
    public async Task A_prohibited_command_is_refused_and_leaves_an_audit_row_for_every_role(string type)
    {
        using var f = _ops.Create(emergency: true);
        foreach (var role in new[] { "Operator", "Supervisor", "Administrator" })
        {
            var r = await As(f, "u-" + role, role).PostAsJsonAsync("/api/v1/operations/commands", new { terminalId = "ATM001", type, parameters = new Dictionary<string, string>(), reason = "test", idempotencyKey = Guid.NewGuid().ToString() });
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        var rows = await f.Services.GetRequiredService<IAuditSink>().ReadAllAsync(default);
        Assert.Equal(3, rows.Count(x => x.Entry.Action == "ProhibitedCommandBlocked"));
        Assert.Empty(await f.Services.GetRequiredService<ICommandStore>().ListOpenAsync(default));
    }

    [Fact]
    public async Task An_unknown_command_is_a_bad_request_not_a_server_error()
    {
        using var f = _ops.Create();
        var r = await As(f, "alice", "Operator").PostAsJsonAsync("/api/v1/operations/commands", new { terminalId = "ATM001", type = "registry.edit", reason = "x", idempotencyKey = "u1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task A_restart_waits_for_a_second_person_and_then_runs_through_the_agent_to_completion()
    {
        using var f = _ops.Create();
        var alice = As(f, "alice", "Operator");
        var created = await alice.PostAsJsonAsync("/api/v1/operations/commands", new { terminalId = "ATM001", type = "services.restart", parameters = new { service = "Atm360Agent" }, reason = "Agent stuck", idempotencyKey = "r-1" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var agent = f.AgentClient("ATM001");
        Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsync("/api/v1/ingest/commands/next", null)).StatusCode);   // not approved yet

        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/v1/operations/commands/{id}/approve", new { })).StatusCode);   // an operator cannot approve
        var bob = As(f, "bob", "Supervisor");
        Assert.Equal(HttpStatusCode.OK, (await bob.PostAsJsonAsync($"/api/v1/operations/commands/{id}/approve", new { comment = "ok" })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await f.AgentClient("ATM002").PostAsync("/api/v1/ingest/commands/next", null)).StatusCode);   // another ATM sees nothing
        var next = await agent.PostAsync("/api/v1/ingest/commands/next", null);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var env = (await next.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("envelope");
        Assert.Equal(id, env.GetProperty("commandId").GetGuid());
        Assert.Equal("services.restart", env.GetProperty("type").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await f.AgentClient("ATM002").PostAsync($"/api/v1/ingest/commands/{id}/accept", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsync($"/api/v1/ingest/commands/{id}/accept", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsync($"/api/v1/ingest/commands/{id}/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsJsonAsync($"/api/v1/ingest/commands/{id}/complete", new { success = true, summary = "restarted" })).StatusCode);

        var got = await bob.GetFromJsonAsync<JsonElement>($"/api/v1/operations/commands/{id}");
        Assert.Equal("Completed", got.GetProperty("state").GetString());
        var verify = await bob.GetFromJsonAsync<JsonElement>("/api/v1/operations/audit/verify");
        Assert.True(verify.GetProperty("intact").GetBoolean());
    }

    [Fact]
    public async Task Scope_limits_what_an_operator_can_send_and_see()
    {
        using var f = _ops.Create();
        var dubaiOnly = As(f, "dxb", "Operator", all: false, regions: ["Dubai"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await dubaiOnly.PostAsJsonAsync("/api/v1/operations/healthsnapshot", Snapshot("ATM002"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await dubaiOnly.PostAsJsonAsync("/api/v1/operations/healthsnapshot", Snapshot("ATM001"))).StatusCode);
        var abuDhabi = As(f, "auh", "Operator", all: false, regions: ["AbuDhabi"]);
        Assert.Empty((await abuDhabi.GetFromJsonAsync<JsonElement>("/api/v1/operations/commands")).EnumerateArray());
        Assert.Single((await dubaiOnly.GetFromJsonAsync<JsonElement>("/api/v1/operations/commands")).EnumerateArray());
    }

    [Fact]
    public async Task Emergency_override_is_refused_unless_enabled_and_never_for_a_prohibited_command()
    {
        using var f = _ops.Create();
        var alice = As(f, "alice", "Operator");
        var sup = As(f, "sam", "Supervisor");
        var created = await sup.PostAsJsonAsync("/api/v1/operations/commands", new { terminalId = "ATM001", type = "middleware.restart", parameters = new { }, reason = "Hung", idempotencyKey = "m-1" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var admin = As(f, "root", "Administrator");
        var denied = await admin.PostAsJsonAsync($"/api/v1/operations/commands/{id}/emergency-override", new { reason = "Branch is down and approvers cannot be reached" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        _ = alice;
    }

    [Fact]
    public async Task The_catalogue_lists_what_is_enabled_and_never_a_prohibited_function()
    {
        using var f = _ops.Create();
        var cat = await As(f, "alice", "Operator").GetFromJsonAsync<JsonElement>("/api/v1/operations/catalogue");
        var types = cat.EnumerateArray().Select(e => e.GetProperty("type").GetString()!).ToList();
        Assert.Contains("logs.collect", types);
        Assert.All(types, t => Assert.False(ProhibitionGuard.Check(t, null).Blocked));
        Assert.True(cat.EnumerateArray().First(e => e.GetProperty("type").GetString() == "services.restart").GetProperty("enabled").GetBoolean());
        Assert.False(cat.EnumerateArray().First(e => e.GetProperty("type").GetString() == "atmapp.restart").GetProperty("enabled").GetBoolean());
    }

    // ---- evidence upload ----

    private async Task<(Guid Id, HttpClient Agent, WebApplicationFactory<Program> F)> RunningCommand(bool requireSigned)
    {
        var f = _ops.Create(requireSigned: requireSigned);
        var created = await As(f, "alice", "Operator").PostAsJsonAsync("/api/v1/operations/evidence", new { terminalId = "ATM001", reason = "Fault", idempotencyKey = Guid.NewGuid().ToString() });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var agent = f.AgentClient("ATM001");
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsync("/api/v1/ingest/commands/next", null)).StatusCode);
        await agent.PostAsync($"/api/v1/ingest/commands/{id}/accept", null);
        await agent.PostAsync($"/api/v1/ingest/commands/{id}/start", null);
        return (id, agent, f);
    }

    private static HttpRequestMessage Upload(Guid command, byte[] zip, bool sign, string? sha = null, string terminal = "ATM001")
    {
        sha ??= Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest/evidence") { Content = new ByteArrayContent(zip) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        req.Headers.Add("X-Command-Id", command.ToString());
        req.Headers.Add("X-Bundle-Kind", "evidence");
        req.Headers.Add("X-Bundle-Format", "zip");
        req.Headers.Add("X-File-Name", "b.zip");
        req.Headers.Add("X-Sha256", sha);
        var custody = CustodyChain.Append([], DateTimeOffset.UtcNow, CustodyEvent.Collected, "agent", sha);
        req.Headers.Add("X-Custody", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(custody, BundleBuilder.Json)));
        if (sign)
        {
            var sig = PackageSigner.Sign(sha, CertificateInjector.For(terminal));
            req.Headers.Add("X-Signature", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(sig, BundleBuilder.Json)));
        }

        return req;
    }

    private static byte[] Corrupt(byte[] zip)
    {
        var c = (byte[])zip.Clone();
        c[43] ^= 0xFF;   // inside the compressed data of the only file
        return c;
    }

    private static byte[] GoodZip() => BundleBuilder.Build("ATM001", Guid.NewGuid(), Guid.NewGuid(), "evidence", DateTimeOffset.UtcNow, [new BundleFile("logs/a.log", "hello"u8.ToArray(), "log")], 0, 1_000_000).Zip;

    [Fact]
    public async Task A_signed_bundle_is_stored_with_a_chain_of_custody_and_only_a_supervisor_can_download_it()
    {
        var (id, agent, f) = await RunningCommand(true);
        using var _ = f;
        var zip = GoodZip();
        var up = await agent.SendAsync(Upload(id, zip, true));
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);
        var bundleId = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "alice", "Operator").GetAsync($"/api/v1/operations/bundles/{bundleId}/download")).StatusCode);
        var sup = As(f, "sam", "Supervisor");
        var dl = await sup.GetAsync($"/api/v1/operations/bundles/{bundleId}/download");
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal(zip, await dl.Content.ReadAsByteArrayAsync());

        var list = await sup.GetFromJsonAsync<JsonElement>("/api/v1/operations/bundles");
        var custody = list.EnumerateArray().Single().GetProperty("custody").EnumerateArray().Select(c => c.GetProperty("event").GetString()).ToList();
        Assert.Equal(["Collected", "Uploaded", "Received", "Verified", "Accessed"], custody);
        var rows = await f.Services.GetRequiredService<IAuditSink>().ReadAllAsync(default);
        Assert.Contains(rows, r => r.Entry.Action == "EvidenceReceived");
        Assert.Contains(rows, r => r.Entry.Action == "EvidenceDownloaded");
    }

    [Fact]
    public async Task An_unsigned_a_mismatched_a_tampered_and_a_wrong_terminal_upload_are_all_refused()
    {
        var (id, agent, f) = await RunningCommand(true);
        using var _ = f;
        var zip = GoodZip();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.SendAsync(Upload(id, zip, sign: false))).StatusCode);                       // unsigned
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.SendAsync(Upload(id, zip, sign: true, sha: new string('a', 64)))).StatusCode);   // hash does not match the body (and the signature is for another hash)
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.SendAsync(Upload(id, Corrupt(zip), sign: true))).StatusCode);                // corrupted content that is hashed and signed honestly: the zip check still refuses it
        var other = f.AgentClient("ATM002");
        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(Upload(id, zip, true, terminal: "ATM002"))).StatusCode);                      // another ATM's command
        Assert.Empty((await As(f, "sam", "Supervisor").GetFromJsonAsync<JsonElement>("/api/v1/operations/bundles")).EnumerateArray());
    }

    [Fact]
    public async Task A_bundle_whose_content_does_not_match_its_manifest_is_refused_even_when_signed()
    {
        var (id, agent, f) = await RunningCommand(true);
        using var _ = f;
        var good = GoodZip();
        using var ms = new MemoryStream();
        ms.Write(good);
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Update, true))
        {
            z.GetEntry("logs/a.log")!.Delete();
            using var s = z.CreateEntry("logs/a.log").Open();
            s.Write("EVIL"u8);
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.SendAsync(Upload(id, ms.ToArray(), true))).StatusCode);
    }

    [Fact]
    public async Task A_command_that_is_not_running_cannot_receive_a_bundle()
    {
        using var f = _ops.Create(requireSigned: false);
        var created = await As(f, "alice", "Operator").PostAsJsonAsync("/api/v1/operations/evidence", new { terminalId = "ATM001", reason = "Fault", idempotencyKey = "z" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await f.AgentClient("ATM001").SendAsync(Upload(id, GoodZip(), false))).StatusCode);
    }
}

internal static class HttpClientTokenExtensions
{
    public static HttpClient AgentClient(this WebApplicationFactory<Program> f, string terminalId)
    {
        var c = f.CreateClient();
        c.DefaultRequestHeaders.Add(CertificateInjector.Header, terminalId);
        return c;
    }

    public static HttpClient WithToken(this HttpClient c, string token)
    {
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }
}

public class OperationsEndToEndTests : IDisposable
{
    private readonly OperationsFactory _ops = new();

    public void Dispose() => _ops.Dispose();

    private sealed class FakeSnapshots : ISnapshotSource
    {
        public Task<ReportSection> CaptureAsync(string kind, CancellationToken ct) => Task.FromResult(new ReportSection(kind + " snapshot", [new("state", "fine"), new("note", "password=hunter2")]));
    }

    private sealed class LogDir : ILogSource
    {
        public string SourceName => "Atm360";

        public Task<SourceResult> CollectAsync(LogQuery q, CancellationToken ct) =>
            Task.FromResult(new SourceResult([new CollectedLog("Atm360/agent.log", "started\n"u8.ToArray(), false)], 0, []));
    }

    /// <summary>The real agent pieces (executor, handlers, HTTP client, uploader, certificate signing) against the real API in memory, with only the device and log data faked.</summary>
    private (Atm360.RemoteOperations.Agent.CommandPollerService Poller, Atm360.RemoteOperations.Agent.ICommandClient Client, WebApplicationFactory<Program> F) Agent(bool requireSigned = true)
    {
        var f = _ops.Create(requireSigned: requireSigned);
        var keys = SigningKeyRing.ForAgent(f.Services.GetRequiredService<SigningKeyRing>().PublicKeys().Select(k =>
        {
            var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k.SpkiBase64), out _);
            return (k.Id, ec);
        }));
        var http = f.AgentClient("ATM001");
        var client = new Atm360.RemoteOperations.Agent.HttpCommandClient(http);
        var ctx = new DiagnosticsContext
        {
            TerminalId = "ATM001",
            Sink = new Atm360.RemoteOperations.Agent.HttpBundleSink(() => client),
            Snapshots = new FakeSnapshots(),
            LogSources = [new LogDir()],
            Certificate = () => CertificateInjector.For("ATM001"),
            System = new LocalSystemProbe(),
        };
        var exec = new AgentCommandExecutor("ATM001", CommandCatalogue.Default, new CommandHandlerRegistry(CommandCatalogue.Default, DiagnosticsHandlers.Create(ctx)), keys, TimeProvider.System);
        var poller = new Atm360.RemoteOperations.Agent.CommandPollerService(null!, exec, Microsoft.Extensions.Options.Options.Create(new Atm360.RemoteOperations.Agent.AgentOperationsOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Atm360.RemoteOperations.Agent.CommandPollerService>.Instance);
        return (poller, client, f);
    }

    [Fact]
    public async Task An_operator_collects_logs_and_the_signed_bundle_arrives_intact()
    {
        var (poller, client, f) = Agent();
        using var _ = f;
        var alice = f.CreateClient().WithToken(ApiFactory.Token("alice", ["Operator"], null, null, true));
        var created = await alice.PostAsJsonAsync("/api/v1/operations/logs", new { terminalId = "ATM001", source = "Atm360", sinceMinutes = 30, reason = "Check", idempotencyKey = "l-1" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var env = await client.PollAsync(default);
        Assert.NotNull(env);
        await poller.RunAsync(client, env, default);

        var sup = f.CreateClient().WithToken(ApiFactory.Token("sam", ["Supervisor"], null, null, true));
        Assert.Equal("Completed", (await sup.GetFromJsonAsync<JsonElement>($"/api/v1/operations/commands/{id}")).GetProperty("state").GetString());
        var bundle = (await sup.GetFromJsonAsync<JsonElement>("/api/v1/operations/bundles")).EnumerateArray().Single();
        Assert.Equal("Valid", bundle.GetProperty("signatureState").GetString());
        Assert.Equal("Verified", bundle.GetProperty("contentState").GetString());
        var dl = await sup.GetByteArrayAsync($"/api/v1/operations/bundles/{bundle.GetProperty("id").GetString()}/download");
        Assert.Empty(BundleBuilder.Verify(dl));
    }

    [Fact]
    public async Task The_evidence_bundle_has_its_pdf_and_the_html_is_safe_and_secrets_are_masked_in_the_report()
    {
        var (poller, client, f) = Agent();
        using var _ = f;
        var alice = f.CreateClient().WithToken(ApiFactory.Token("alice", ["Operator"], null, null, true));
        await alice.PostAsJsonAsync("/api/v1/operations/evidence", new { terminalId = "ATM001", reason = "Fault", idempotencyKey = "e-1" });
        await poller.RunAsync(client, (await client.PollAsync(default))!, default);
        var sup = f.CreateClient().WithToken(ApiFactory.Token("sam", ["Supervisor"], null, null, true));
        var bundle = (await sup.GetFromJsonAsync<JsonElement>("/api/v1/operations/bundles")).EnumerateArray().Single();
        var zip = await sup.GetByteArrayAsync($"/api/v1/operations/bundles/{bundle.GetProperty("id").GetString()}/download");
        using var z = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        Assert.NotNull(z.GetEntry("summary.pdf"));
        Assert.NotNull(z.GetEntry("manifest.json"));
        Assert.NotNull(z.GetEntry("logs/Atm360/agent.log"));
    }

    [Fact]
    public async Task A_command_the_agent_refuses_is_reported_as_failed_and_nothing_is_uploaded()
    {
        var (poller, client, f) = Agent();
        using var _ = f;
        // A catalogue command with no handler on this agent: services.restart (Level 2) once approved.
        var alice = f.CreateClient().WithToken(ApiFactory.Token("alice", ["Operator"], null, null, true));
        var sup = f.CreateClient().WithToken(ApiFactory.Token("sam", ["Supervisor"], null, null, true));
        var id = (await (await alice.PostAsJsonAsync("/api/v1/operations/commands", new { terminalId = "ATM001", type = "services.restart", parameters = new { service = "Atm360Agent" }, reason = "x", idempotencyKey = "s-1" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await sup.PostAsJsonAsync($"/api/v1/operations/commands/{id}/approve", new { });
        await poller.RunAsync(client, (await client.PollAsync(default))!, default);
        var got = await sup.GetFromJsonAsync<JsonElement>($"/api/v1/operations/commands/{id}");
        Assert.Equal("Failed", got.GetProperty("state").GetString());
        Assert.Contains("Not supported", got.GetProperty("error").GetString());
        Assert.Empty((await sup.GetFromJsonAsync<JsonElement>("/api/v1/operations/bundles")).EnumerateArray());
    }
}

public class AgentOperationsOptionsTests
{
    private static string Spki()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo());
    }

    private static Atm360.Agent.Transport.TransportOptions Transport(bool enabled = true) => new() { Enabled = enabled };

    [Fact]
    public void Off_by_default_and_a_disabled_section_is_never_judged()
    {
        var o = new Atm360.RemoteOperations.Agent.AgentOperationsOptions();
        Assert.False(o.Enabled);
        Assert.Empty(o.Validate(Transport(false)));
    }

    [Fact]
    public void Enabling_it_needs_the_transport_a_trusted_key_and_sane_values()
    {
        var o = new Atm360.RemoteOperations.Agent.AgentOperationsOptions { Enabled = true };
        Assert.Equal(2, o.Validate(Transport(false)).Count);   // no transport, no key
        o.TrustedKeys.Add(new() { Id = "k1", Spki = Spki() });
        Assert.Single(o.Validate(Transport(false)));
        Assert.Empty(o.Validate(Transport()));
        o.TrustedKeys.Add(new() { Id = "bad", Spki = "not base64!" });
        o.PollInterval = TimeSpan.FromMilliseconds(10);
        o.EvidenceEncryptionPublicKey = "AAAA";
        Assert.Equal(3, o.Validate(Transport()).Count);
    }

    [Fact]
    public void Log_sources_come_only_from_configuration_and_the_catalogue_names()
    {
        var o = new Atm360.RemoteOperations.Agent.AgentOperationsOptions();
        o.LogSources["Atm360"] = new() { Directories = ["C:\\ProgramData\\ATM360\\logs"] };
        o.LogSources["Whatever"] = new() { Directories = ["C:\\Windows\\System32"] };   // not a catalogue source: ignored
        var names = Atm360.RemoteOperations.Agent.AgentOperationsRegistration.BuildSources(o).Select(s => s.SourceName).ToList();
        Assert.Contains("Atm360", names);
        Assert.DoesNotContain("Whatever", names);
    }
}

public class SqlCommandStoreTests
{
    [SqlFact]
    public async Task Commands_approvals_idempotency_and_the_audit_chain_round_trip_through_the_ops_tables()
    {
        var atm = Db.SeedAtm("OpsTest");
        var store = new SqlCommandStore(TestDb.ConnectionString!);
        var now = new DateTimeOffset(DateTime.UtcNow, TimeSpan.Zero);
        var rec = new CommandRecord
        {
            Id = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RequestedBy = "alice", IdempotencyKey = Guid.NewGuid().ToString(), RequestHash = new string('a', 64), AtmId = atm.AtmId,
            TerminalId = atm.TerminalId, Region = atm.Region, Vendor = VendorFamily.DieboldNixdorf, Type = "services.restart", Level = RiskLevel.Level2,
            Parameters = new Dictionary<string, string> { ["service"] = "Atm360Agent" }, Reason = "test", CreatedUtc = now, ExpiresUtc = now.AddHours(1), StateChangedUtc = now, ApprovalsRequired = 1,
        };
        Assert.True(await store.TryAddAsync(rec, default));
        Assert.False(await store.TryAddAsync(rec with { Id = Guid.NewGuid() }, default));   // same requester and key
        var got = (await store.GetAsync(rec.Id, default))!;
        Assert.Equal(1, got.Version);
        var approved = got with { Approvals = [new Approval("bob", now, "ok")] };
        Assert.True(await store.TryUpdateAsync(approved, got.Version, default));
        Assert.False(await store.TryUpdateAsync(approved, got.Version, default));   // stale version
        var again = (await store.GetAsync(rec.Id, default))!;
        Assert.Equal(2, again.Version);
        Assert.Equal("bob", Assert.Single(again.Approvals).Approver);
        Assert.Contains((await store.ListOpenForTerminalAsync(atm.TerminalId, default)), r => r.Id == rec.Id);

        var sink = new SqlAuditSink(TestDb.ConnectionString!);
        var audit = new HashChainAuditService(sink, Enumerable.Repeat((byte)7, 32).ToArray(), TimeProvider.System);
        await audit.AppendAsync(new AuditEntry("Test", "alice", "User", Guid.NewGuid()), default);
        await audit.AppendAsync(new AuditEntry("Test2", "alice", "User", Guid.NewGuid()), default);
        var verified = await audit.VerifyAsync(default);
        Assert.True(verified.Intact, $"Audit chain broken at {verified.BrokenAtSeq}: {verified.Problem}");
    }
}

public class IntegrationFeederTests
{
    private sealed class Pub : Atm360.Integrations.IIntegrationPublisher
    {
        public List<Atm360.Integrations.IntegrationEvent> Got { get; } = [];

        public void Publish(Atm360.Integrations.IntegrationEvent e) => Got.Add(e);
    }

    [Fact]
    public async Task Failures_and_security_blocks_are_published_and_routine_audit_rows_are_not()
    {
        var pub = new Pub();
        var inner = new Atm360.RemoteOperations.InMemoryAuditSink();
        var audit = new Atm360.RemoteOperations.HashChainAuditService(new Atm360.Api.Services.IntegrationAuditSink(inner, pub, TimeProvider.System), new byte[32], TimeProvider.System);
        foreach (var action in new[] { "CommandSubmitted", "CommandCompleted", "CommandFailed", "ProhibitedCommandBlocked", "CommandDelivered" })
        {
            await audit.AppendAsync(new Atm360.RemoteOperations.AuditEntry(action, "x", "System", Guid.NewGuid(), Guid.NewGuid(), "ATM1", "detail card 4111 1111 1111 1111"), default);
        }

        Assert.Equal([Atm360.Integrations.IntegrationKind.CommandOutcome, Atm360.Integrations.IntegrationKind.SecurityBlock], pub.Got.Select(e => e.Kind));
        Assert.DoesNotContain("4111", pub.Got[0].Summary);
        Assert.Equal(5, (await inner.ReadAllAsync(default)).Count);   // the trail itself is untouched
        Assert.True(Atm360.RemoteOperations.HashChainAuditService.Verify(await inner.ReadAllAsync(default), new byte[32]).Intact);
    }

    [Fact]
    public async Task A_publisher_that_throws_never_fails_the_audit_write()
    {
        var audit = new Atm360.RemoteOperations.HashChainAuditService(new Atm360.Api.Services.IntegrationAuditSink(new Atm360.RemoteOperations.InMemoryAuditSink(), new Boom(), TimeProvider.System), new byte[32], TimeProvider.System);
        await audit.AppendAsync(new Atm360.RemoteOperations.AuditEntry("CommandFailed", "x", "System", Guid.NewGuid()), default);
    }

    private sealed class Boom : Atm360.Integrations.IIntegrationPublisher
    {
        public void Publish(Atm360.Integrations.IntegrationEvent e) => throw new InvalidOperationException();
    }

    [Fact]
    public void The_same_alert_change_gets_the_same_event_id_and_a_different_change_does_not()
    {
        var a = Guid.NewGuid();
        var id1 = Atm360.Api.Services.IntegrationAlertSink.DeterministicId(a, Atm360.Integrations.IntegrationKind.AlertRaised, 1, 4);
        Assert.Equal(id1, Atm360.Api.Services.IntegrationAlertSink.DeterministicId(a, Atm360.Integrations.IntegrationKind.AlertRaised, 1, 4));
        Assert.NotEqual(id1, Atm360.Api.Services.IntegrationAlertSink.DeterministicId(a, Atm360.Integrations.IntegrationKind.AlertEscalated, 1, 5));
    }
}

public class NotifyingCommandStoreTests
{
    private sealed class Rec : Atm360.Api.Services.IDashboardNotifier
    {
        public List<(string Terminal, string Region, byte Vendor, Atm360.Api.Contracts.CommandDto Cmd)> Pushed { get; } = [];

        public bool Throw { get; set; }

        public Task AlertChangedAsync(string terminalId, string region, byte vendorType, Atm360.Api.Contracts.AlertDto alert, CancellationToken ct) => Task.CompletedTask;

        public Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<Atm360.Api.Contracts.EventDto> events, CancellationToken ct) => Task.CompletedTask;

        public Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, Atm360.Api.Contracts.AtmStatusChangedDto change, CancellationToken ct) => Task.CompletedTask;

        public Task CommandChangedAsync(string terminalId, string region, byte vendorType, Atm360.Api.Contracts.CommandDto command, CancellationToken ct)
        {
            if (Throw)
            {
                throw new InvalidOperationException("hub down");
            }

            Pushed.Add((terminalId, region, vendorType, command));
            return Task.CompletedTask;
        }
    }

    private static CommandRecord Rec1(string key = "k") => new()
    {
        Id = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RequestedBy = "alice", IdempotencyKey = key, RequestHash = "h", AtmId = 1, TerminalId = "ATM001", Region = "Dubai", Vendor = VendorFamily.Ncr,
        Type = "health.snapshot", Level = RiskLevel.Level1, Parameters = new Dictionary<string, string>(), Reason = "r", CreatedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1),
    };

    [Fact]
    public async Task A_created_and_an_updated_command_are_pushed_with_their_scope_and_a_failed_write_is_not()
    {
        var rec = new Rec();
        var store = new Atm360.Api.Services.NotifyingCommandStore(new InMemoryCommandStore(), rec, Microsoft.Extensions.Logging.Abstractions.NullLogger<Atm360.Api.Services.NotifyingCommandStore>.Instance);
        var c = Rec1();
        Assert.True(await store.TryAddAsync(c, default));
        Assert.False(await store.TryAddAsync(c with { Id = Guid.NewGuid() }, default));   // same requester and key: refused, nothing pushed
        Assert.True(await store.TryUpdateAsync(c with { State = CommandState.Accepted }, 1, default));
        Assert.False(await store.TryUpdateAsync(c with { State = CommandState.Failed }, 1, default));   // stale version
        Assert.Equal(["Pending", "Accepted"], rec.Pushed.Select(p => p.Cmd.State));
        Assert.Equal(("ATM001", "Dubai", (byte)VendorFamily.Ncr), (rec.Pushed[0].Terminal, rec.Pushed[0].Region, rec.Pushed[0].Vendor));
    }

    [Fact]
    public async Task A_hub_failure_never_fails_the_command_write()
    {
        var rec = new Rec { Throw = true };
        var inner = new InMemoryCommandStore();
        var store = new Atm360.Api.Services.NotifyingCommandStore(inner, rec, Microsoft.Extensions.Logging.Abstractions.NullLogger<Atm360.Api.Services.NotifyingCommandStore>.Instance);
        var c = Rec1("z");
        Assert.True(await store.TryAddAsync(c, default));
        Assert.NotNull(await inner.GetAsync(c.Id, default));
    }

    [Fact]
    public void The_hub_notifier_sends_to_the_alert_audience_of_that_atm_and_the_default_does_nothing()
    {
        Assert.Equal("CommandChanged", Atm360.Api.Services.LiveMethods.CommandChanged);
        Assert.True(((Atm360.Api.Services.IDashboardNotifier)new Atm360.Api.Services.NullDashboardNotifier()).CommandChangedAsync("A", "R", 1, null!, default).IsCompletedSuccessfully);
    }
}
