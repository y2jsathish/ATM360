using System.Net;
using System.Security.Cryptography;
using System.Text;
using Atm360.Ej;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class EjDownloadEndpointTests : IDisposable
{
    private readonly OperationsFactory _ops = new();
    private readonly string _store = Directory.CreateTempSubdirectory("atm360-ej").FullName;
    private readonly byte[] _auditKey = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _blobKey = RandomNumberGenerator.GetBytes(32);
    private readonly InMemoryEjAccessSink _sink = new();
    private static readonly EjSource Src = new("Journal", "EJ.log");

    public void Dispose()
    {
        _ops.Dispose();
        try { Directory.Delete(_store, true); } catch (IOException) { }
    }

    private WebApplicationFactory<Program> Create(IEjAccessAudit? audit = null)
    {
        var keyFile = Path.Combine(_store, "audit.key");
        File.WriteAllBytes(keyFile, _auditKey);
        return _ops.Create().WithWebHostBuilder(b =>
        {
            b.UseSetting("Ej:Enabled", "true");
            b.UseSetting("Ej:StorePath", _store);
            b.UseSetting("Ej:AccessAuditKeyFile", keyFile);
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IEjKeyProvider>();
                s.AddSingleton<IEjKeyProvider>(new StaticKeyProvider("k1", _blobKey));
                s.RemoveAll<IEjBatchIndex>();
                s.AddSingleton<IEjBatchIndex>(new InMemoryEjBatchIndex());
                s.RemoveAll<IEjAccessSink>();
                s.AddSingleton<IEjAccessSink>(_sink);
                s.RemoveAll<IEjAccessAudit>();
                s.AddSingleton(audit ?? new EjAccessChain(_sink, _auditKey, TimeProvider.System));
            });
        });
    }

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string[] roles, bool all = true, string[]? regions = null) =>
        f.CreateClient().WithToken(ApiFactory.Token(user, roles, regions, null, all));

    private static async Task SeedAsync(WebApplicationFactory<Program> f, string terminal, params long[] sequences)
    {
        var ingest = f.Services.GetRequiredService<EjIngest>();
        long offset = 0;
        foreach (var n in sequences)
        {
            var data = Encoding.Latin1.GetBytes($"journal line {n}\n");
            await ingest.AcceptAsync(terminal, new EjBatch(Src, 1, n, offset, offset + data.Length, data, Hashing.Sha256(data), true, false), default);
            offset += data.Length;
        }
    }

    private static readonly string[] Reader = ["Supervisor", "EjReader"];

    private static object Req(string terminal = "ATM001", long from = 1, long to = 10, string reason = "Disputed withdrawal case 4471") =>
        new { terminalId = terminal, rootId = Src.RootId, sourceFileName = Src.Name, fromSequence = from, toSequence = to, reason };

    [Fact]
    public async Task Content_needs_a_supervisor_who_also_holds_the_EjReader_grant()
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().PostJsonAsync("/api/v1/ej/download", Req())).StatusCode);
        foreach (var role in new[] { "Viewer", "Operator", "Supervisor", "Administrator", "Auditor", "EjReader" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "x", [role]).PostJsonAsync("/api/v1/ej/download", Req())).StatusCode);
        }

        Assert.Empty(_sink.Rows);
    }

    [Fact]
    public async Task A_reader_gets_the_journal_and_the_access_is_recorded_with_the_reason()
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1, 2, 3);
        var r = await As(f, "erin", Reader).PostJsonAsync("/api/v1/ej/download", Req(from: 1, to: 3));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("journal line 1\njournal line 2\njournal line 3\n", await r.Content.ReadAsStringAsync());
        Assert.Equal("no-store", r.Headers.CacheControl?.ToString());
        Assert.Equal("true", r.Headers.GetValues("X-Ej-Masked").Single());
        var row = Assert.Single(_sink.Rows);
        Assert.Equal(("erin", "Download", 1), (row.Entry.Actor, row.Entry.Action, row.Entry.AtmId));
        Assert.Contains("Disputed withdrawal case 4471", row.Entry.Reason);
        Assert.Contains("Journal/EJ.log #1-3", row.Entry.Reason);
        Assert.DoesNotContain("journal line", row.Entry.Reason);
        Assert.True(EjAccessChain.Verify(_sink.Rows, _auditKey).Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no")]
    [InlineData("    ")]
    public async Task A_missing_or_token_reason_is_refused_and_nothing_is_recorded_or_released(string reason)
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1);
        var r = await As(f, "erin", Reader).PostJsonAsync("/api/v1/ej/download", Req(reason: reason));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Empty(_sink.Rows);
    }

    [Fact]
    public async Task A_terminal_outside_the_callers_scope_looks_like_it_does_not_exist_and_leaves_no_audit_row()
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1);   // ATM001 is in Dubai
        var narrow = As(f, "erin", Reader, all: false, regions: ["AbuDhabi"]);
        Assert.Equal(HttpStatusCode.NotFound, (await narrow.PostJsonAsync("/api/v1/ej/download", Req())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "erin", Reader).PostJsonAsync("/api/v1/ej/download", Req(terminal: "NOPE"))).StatusCode);
        Assert.Empty(_sink.Rows);
    }

    [Fact]
    public async Task An_empty_range_is_not_found_and_an_oversize_or_huge_range_is_refused()
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1);
        var c = As(f, "erin", Reader);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostJsonAsync("/api/v1/ej/download", Req(from: 50, to: 60))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostJsonAsync("/api/v1/ej/download", Req(from: 1, to: 100000))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostJsonAsync("/api/v1/ej/download", Req(from: 5, to: 2))).StatusCode);
        Assert.Empty(_sink.Rows);
    }

    private sealed class FailingAudit : IEjAccessAudit
    {
        public Task AppendAsync(EjAccessEntry entry, CancellationToken ct) => throw new InvalidOperationException("down");
    }

    [Fact]
    public async Task When_the_access_cannot_be_recorded_nothing_is_released()
    {
        using var f = Create(new FailingAudit());
        await SeedAsync(f, "ATM001", 1);
        var r = await As(f, "erin", Reader).PostJsonAsync("/api/v1/ej/download", Req());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.DoesNotContain("journal line", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_tampered_blob_releases_nothing_but_the_attempt_is_still_recorded()
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1);
        foreach (var file in Directory.GetFiles(Path.Combine(_store, "blobs"), "*.ejb"))
        {
            var b = File.ReadAllBytes(file);
            b[^1] ^= 0xFF;
            File.WriteAllBytes(file, b);
        }

        var r = await As(f, "erin", Reader).PostJsonAsync("/api/v1/ej/download", Req());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.DoesNotContain("journal line", await r.Content.ReadAsStringAsync());
        Assert.Single(_sink.Rows);
    }

    [Fact]
    public async Task The_access_chain_can_be_verified_by_a_supervisor_and_a_forged_row_is_reported()
    {
        using var f = Create();
        await SeedAsync(f, "ATM001", 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "olga", ["Operator"]).GetAsync("/api/v1/ej/access-audit/verify")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(f, "erin", Reader).PostJsonAsync("/api/v1/ej/download", Req())).StatusCode);

        var sup = As(f, "sam", ["Supervisor"]);
        var ok = await (await sup.GetAsync("/api/v1/ej/access-audit/verify")).ReadAsync<Atm360.Api.Contracts.EjAccessVerifyDto>();
        Assert.True(ok.Ok);
        Assert.Equal(1, ok.Rows);

        // A row appended without the key cannot have a valid hash.
        var head = (await _sink.HeadAsync(default))!.Value;
        var forged = new EjAccessRow(head.Seq + 1, DateTimeOffset.UtcNow, new("mallory", "Download", 1, "Looks like a normal reason", null), head.RowHash, new string('a', 64));
        Assert.True(await _sink.TryAppendAsync(forged, default));
        var bad = await (await sup.GetAsync("/api/v1/ej/access-audit/verify")).ReadAsync<Atm360.Api.Contracts.EjAccessVerifyDto>();
        Assert.False(bad.Ok);
        Assert.Equal(2, bad.BadSeq);
        Assert.DoesNotContain("mallory", System.Text.Json.JsonSerializer.Serialize(bad));
    }
}
