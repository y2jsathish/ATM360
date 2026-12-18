using System.Net;
using System.Net.Http.Headers;
using Atm360.Api.Contracts;
using Atm360.FileTransfer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atm360.Api.Tests;

public class TransferLibraryEndpointTests : IDisposable
{
    private readonly OperationsFactory _ops = new();
    private readonly string _store = Directory.CreateTempSubdirectory("atm360-xfer").FullName;
    private string Outbound => Path.Combine(_store, "outbound");

    public void Dispose()
    {
        _ops.Dispose();
        try { Directory.Delete(_store, true); } catch (IOException) { }
    }

    private WebApplicationFactory<Program> Create(bool enabled = true) => _ops.Create().WithWebHostBuilder(b =>
    {
        b.UseSetting("FileTransfer:Enabled", enabled.ToString());
        b.UseSetting("FileTransfer:StorePath", _store);
        b.UseSetting("FileTransfer:OutboundPath", Outbound);
        b.UseSetting("FileTransfer:MaxFileMegabytes", "1");
        b.ConfigureServices(s => { s.RemoveAll<ITransferLog>(); s.AddSingleton<ITransferLog>(new InMemoryTransferLog()); });
    });

    private static HttpClient As(WebApplicationFactory<Program> f, string user, string role) => f.CreateClient().WithToken(ApiFactory.Token(user, [role], null, null, true));

    private static Task<HttpResponseMessage> Put(HttpClient c, string name, byte[] body) =>
        c.PutAsync("/api/v1/operations/transfer-library/" + Uri.EscapeDataString(name), new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } });

    [Fact]
    public async Task Only_a_supervisor_can_list_or_add_library_files()
    {
        using var f = Create();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/operations/transfer-library")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "alice", "Operator").GetAsync("/api/v1/operations/transfer-library")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(As(f, "alice", "Operator"), "a.dat", [1])).StatusCode);
        Assert.False(Directory.Exists(Outbound) && Directory.GetFiles(Outbound).Length > 0);
    }

    [Fact]
    public async Task A_supervisor_adds_a_file_and_sees_its_hash_but_cannot_overwrite_it()
    {
        using var f = Create();
        var sup = As(f, "sam", "Supervisor");
        var ok = await Put(sup, "patch.dat", "hello"u8.ToArray());
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var added = await ok.ReadAsync<LibraryFileDto>();
        Assert.Equal(Hex.Sha256("hello"u8), added.Sha256);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(sup, "patch.dat", "other"u8.ToArray())).StatusCode);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(Outbound, "patch.dat")));
        var list = await (await sup.GetAsync("/api/v1/operations/transfer-library")).ReadAsync<LibraryFileDto[]>();
        Assert.Equal("patch.dat", Assert.Single(list).Name);
    }

    [Theory]
    [InlineData("run.exe")]
    [InlineData("setup.ps1")]
    [InlineData("..%2Fx.txt")]
    public async Task Executable_and_traversal_names_are_refused(string name)
    {
        using var f = Create();
        var r = await As(f, "sam", "Supervisor").PutAsync("/api/v1/operations/transfer-library/" + name, new ByteArrayContent([1]));
        Assert.True(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, r.StatusCode.ToString());
        Assert.False(Directory.Exists(Outbound) && Directory.GetFiles(Outbound, "*", SearchOption.AllDirectories).Length > 0);
    }

    [Fact]
    public async Task A_file_over_the_limit_is_refused_and_leaves_nothing()
    {
        using var f = Create();
        var r = await Put(As(f, "sam", "Supervisor"), "big.dat", new byte[(1024 * 1024) + 1]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
        Assert.False(Directory.Exists(Outbound) && Directory.GetFiles(Outbound).Length > 0);
    }

    [Fact]
    public async Task The_endpoints_do_not_exist_when_file_transfer_is_off()
    {
        using var f = Create(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await As(f, "sam", "Supervisor").GetAsync("/api/v1/operations/transfer-library")).StatusCode);
    }

    [Fact]
    public async Task A_download_needs_a_completed_atm_to_server_transfer_in_scope()
    {
        using var f = Create();
        var sup = As(f, "sam", "Supervisor");
        Assert.Equal(HttpStatusCode.NotFound, (await sup.GetAsync($"/api/v1/operations/transfers/{Guid.NewGuid()}/download")).StatusCode);

        var host = f.Services.GetRequiredService<TransferHost>();
        var log = f.Services.GetRequiredService<ITransferLog>();
        var now = DateTimeOffset.UtcNow;
        var sha = Hex.Sha256("journal"u8);
        var done = Guid.NewGuid();
        var running = Guid.NewGuid();
        var pushed = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(host.PathFor(done))!);
        foreach (var id in new[] { done, running, pushed }) { await File.WriteAllTextAsync(host.PathFor(id), "journal"); }
        await log.BeginAsync(new TransferRecord(done, Guid.NewGuid(), 1, "ATM001", TransferDirection.AtmToServer, "Logs", "app/a.log", 7, 1024, 7, sha, TransferState.Running, 1, now, now, null, null), default);
        await log.FinishAsync(done, TransferState.Completed, sha, null, now, default);
        await log.BeginAsync(new TransferRecord(running, Guid.NewGuid(), 1, "ATM001", TransferDirection.AtmToServer, "Logs", "b.log", 7, 1024, 3, sha, TransferState.Running, 1, now, now, null, null), default);
        await log.BeginAsync(new TransferRecord(pushed, Guid.NewGuid(), 1, "ATM001", TransferDirection.ServerToAtm, "Logs", "c.log", 7, 0, 0, sha, TransferState.Running, 1, now, now, null, null), default);
        await log.FinishAsync(pushed, TransferState.Completed, sha, null, now, default);

        var ok = await sup.GetAsync($"/api/v1/operations/transfers/{done}/download");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("journal", await ok.Content.ReadAsStringAsync());
        Assert.Equal(sha, ok.Headers.GetValues("X-File-Sha256").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await sup.GetAsync($"/api/v1/operations/transfers/{running}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await sup.GetAsync($"/api/v1/operations/transfers/{pushed}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(f, "alice", "Operator").GetAsync($"/api/v1/operations/transfers/{done}/download")).StatusCode);
    }
}
