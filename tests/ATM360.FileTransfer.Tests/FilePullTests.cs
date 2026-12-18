using System.Net;
using System.Text;
using Atm360.FileTransfer;
using Atm360.RemoteOperations;
using Atm360.RemoteOperations.Agent;
using Xunit;

namespace Atm360.FileTransfer.Tests;

public class FilePullHandlerTests
{
    private static (FilePullHandler H, TransferHost Host, Fixture F) Make(Fixture f, long max = 10_000_000)
    {
        var host = f.Host(max);
        var policy = new TransferPolicy([new TransferRoot("Logs", f.Atm, true, false, 5_000_000)], 0, new Space());
        var runner = new TransferRunner(policy, new TransferOptions { ChunkSize = 1024, MaxAttempts = 1, Delay = (_, _) => Task.CompletedTask });
        return (new FilePullHandler(runner, host), host, f);
    }

    private sealed class Space : IDiskSpace
    {
        public long FreeBytes(string path) => long.MaxValue;
    }

    private static HandlerContext Ctx(string name, Guid? id = null) => new(id ?? Guid.NewGuid(), Guid.NewGuid(), "DN200V-LAB01", new Dictionary<string, string> { ["name"] = name });

    [Fact]
    public async Task An_approved_file_is_copied_to_a_server_path_chosen_from_the_command_id_and_verified()
    {
        using var f = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        await File.WriteAllBytesAsync(Path.Combine(f.Atm, "a.log"), data);
        var (h, host, _) = Make(f);
        var id = Guid.NewGuid();
        var r = await h.HandleAsync(Ctx("Logs/a.log", id), default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(data, await File.ReadAllBytesAsync(host.PathFor(id)));
    }

    [Theory]
    [InlineData("Logs/../secret.txt")]
    [InlineData("Other/a.log")]
    [InlineData("Logs/missing.log")]
    [InlineData("noslash")]
    public async Task Unsafe_unknown_or_missing_files_are_refused_and_nothing_is_stored(string name)
    {
        using var f = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(f.Dir, "secret.txt"), "x");
        var (h, host, _) = Make(f);
        var id = Guid.NewGuid();
        var r = await h.HandleAsync(Ctx(name, id), default);
        Assert.False(r.Success);
        Assert.False(File.Exists(host.PathFor(id)));
    }

    [Fact]
    public async Task A_file_over_the_root_limit_is_refused()
    {
        using var f = new Fixture();
        await File.WriteAllBytesAsync(Path.Combine(f.Atm, "big.log"), new byte[6_000_000]);
        Assert.False((await Make(f).H.HandleAsync(Ctx("Logs/big.log"), default)).Success);
    }

    [Fact]
    public async Task A_file_over_the_servers_limit_is_refused_and_the_error_is_reported()
    {
        using var f = new Fixture();
        await File.WriteAllBytesAsync(Path.Combine(f.Atm, "a.log"), new byte[4000]);
        var r = await Make(f, max: 100).H.HandleAsync(Ctx("Logs/a.log"), default);
        Assert.False(r.Success);
    }
}

public class FileTransferAgentOptionsTests
{
    private static FileTransferAgentOptions Good() => new() { Enabled = true, Roots = [new() { RootId = "Logs", Path = OperatingSystem.IsWindows() ? @"C:\logs" : "/logs" }] };

    [Fact]
    public void Disabled_is_valid_and_a_good_policy_is_valid()
    {
        Assert.Empty(new FileTransferAgentOptions().Validate());
        Assert.Empty(Good().Validate());
    }

    [Fact]
    public void Roots_are_required_absolute_local_unique_and_sized()
    {
        var none = Good();
        none.Roots.Clear();
        Assert.NotEmpty(none.Validate());
        foreach (var bad in new[] { "logs", @"\\server\share", "..\\x" })
        {
            var o = Good();
            o.Roots[0].Path = bad;
            Assert.NotEmpty(o.Validate());
        }

        var dup = Good();
        dup.Roots.Add(new() { RootId = "logs", Path = dup.Roots[0].Path });
        Assert.NotEmpty(dup.Validate());
        var id = Good();
        id.Roots[0].RootId = "a/b";
        Assert.NotEmpty(id.Validate());
        var big = Good();
        big.Roots[0].MaxFileMegabytes = 5000;
        Assert.NotEmpty(big.Validate());
    }
}

public class HttpUploadChannelTests
{
    private sealed class H(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public List<(string Method, string Path, string Offset)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Seen.Add((r.Method.Method, r.RequestUri!.AbsolutePath, r.Headers.TryGetValues("X-Offset", out var v) ? v.First() : string.Empty));
            return Task.FromResult(f(r));
        }
    }

    private static HttpUploadChannel Chan(H h) => new(() => new HttpClient(h) { BaseAddress = new Uri("https://server/") });

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_three_calls_use_the_transfer_id_in_the_path_and_send_the_offset_as_a_header()
    {
        var id = Guid.NewGuid();
        var h = new H(r => r.RequestUri!.AbsolutePath.EndsWith("begin", StringComparison.Ordinal) ? Json("""{"confirmedOffset":0}""") : r.RequestUri.AbsolutePath.EndsWith("chunk", StringComparison.Ordinal) ? Json("""{"outcome":0,"confirmedOffset":3}""") : Json("""{"ok":true,"error":null,"sha256":"x"}"""));
        var c = Chan(h);
        Assert.Equal(0, await c.BeginAsync(id, 3, 1024, new string('a', 64), default));
        Assert.Equal(3, (await c.SendChunkAsync(id, 0, new byte[3], new string('b', 64), default)).ConfirmedOffset);
        Assert.True((await c.CompleteAsync(id, default)).Ok);
        Assert.All(h.Seen, s => Assert.Contains(id.ToString(), s.Path, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("0", h.Seen[1].Offset);
    }

    [Fact]
    public async Task A_refusal_stops_the_retry_loop_but_a_server_error_is_retryable()
    {
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Chan(new H(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).BeginAsync(id, 1, 1024, new string('a', 64), default));
        await Assert.ThrowsAsync<HttpRequestException>(() => Chan(new H(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))).BeginAsync(id, 1, 1024, new string('a', 64), default));
        Assert.False((await Chan(new H(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity))).CompleteAsync(id, default)).Ok);
    }
}

public class FilePushHandlerTests
{
    private sealed class Source(byte[] data, string? reportedHash = null) : IPushSource
    {
        public bool? Done { get; private set; }

        public string? DoneError { get; private set; }

        public Task<PushInfo> InfoAsync(Guid id, CancellationToken ct) => Task.FromResult(new PushInfo(data.Length, reportedHash ?? Hex.Sha256(data)));

        public Task<ReadOnlyMemory<byte>> GetChunkAsync(Guid id, long offset, int length, CancellationToken ct) => Task.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)offset, (int)Math.Min(length, data.Length - offset)));

        public Task DoneAsync(Guid id, bool ok, string? error, CancellationToken ct)
        {
            Done = ok;
            DoneError = error;
            return Task.CompletedTask;
        }
    }

    private sealed class Space : IDiskSpace
    {
        public long FreeBytes(string path) => long.MaxValue;
    }

    private static FilePushHandler Make(Fixture f, Source src, bool allowWrite = true, bool allowOverwriteRoot = false)
    {
        var policy = new TransferPolicy([new TransferRoot("Config", f.Atm, true, allowWrite, 5_000_000, allowOverwriteRoot)], 0, new Space());
        return new FilePushHandler(new TransferRunner(policy, new TransferOptions { ChunkSize = 1024, MaxAttempts = 1, Delay = (_, _) => Task.CompletedTask }), src);
    }

    private static HandlerContext Ctx(string name, string sha) => new(Guid.NewGuid(), Guid.NewGuid(), "DN200V-LAB01", new Dictionary<string, string> { ["name"] = name, ["source"] = "Outbound/x", ["sha256"] = sha });

    private static byte[] Data()
    {
        var d = new byte[3000];
        Random.Shared.NextBytes(d);
        return d;
    }

    [Fact]
    public async Task A_new_file_with_the_approved_hash_is_written_and_reported_done()
    {
        using var f = new Fixture();
        var d = Data();
        var src = new Source(d);
        var r = await Make(f, src).HandleAsync(Ctx("Config/new.json", Hex.Sha256(d)), default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(d, await File.ReadAllBytesAsync(Path.Combine(f.Atm, "new.json")));
        Assert.True(src.Done);
    }

    [Fact]
    public async Task A_server_file_that_does_not_hash_to_the_approved_value_writes_nothing()
    {
        using var f = new Fixture();
        var d = Data();
        var src = new Source(d);
        var r = await Make(f, src).HandleAsync(Ctx("Config/new.json", new string('0', 64)), default);
        Assert.False(r.Success);
        Assert.False(File.Exists(Path.Combine(f.Atm, "new.json")));
        Assert.False(src.Done);
    }

    [Fact]
    public async Task Bytes_that_differ_from_the_hash_the_server_claimed_are_discarded()
    {
        using var f = new Fixture();
        var d = Data();
        var claimed = Hex.Sha256(new byte[3000]);
        var r = await Make(f, new Source(d, claimed)).HandleAsync(Ctx("Config/new.json", claimed), default);
        Assert.False(r.Success);
        Assert.False(File.Exists(Path.Combine(f.Atm, "new.json")));
    }

    [Fact]
    public async Task An_existing_file_is_never_overwritten_even_when_the_root_allows_overwrite()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Atm, "keep.json");
        await File.WriteAllTextAsync(path, "original");
        var d = Data();
        var r = await Make(f, new Source(d), allowOverwriteRoot: true).HandleAsync(Ctx("Config/keep.json", Hex.Sha256(d)), default);
        Assert.False(r.Success);
        Assert.Equal("original", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("Config/run.exe")]
    [InlineData("Config/x.ps1")]
    [InlineData("Config/x.bat")]
    public async Task Executable_and_script_files_are_refused(string name)
    {
        using var f = new Fixture();
        var d = Data();
        Assert.False((await Make(f, new Source(d)).HandleAsync(Ctx(name, Hex.Sha256(d)), default)).Success);
        Assert.Empty(Directory.GetFiles(f.Atm));
    }

    [Fact]
    public async Task A_folder_that_does_not_allow_writing_refuses_the_push()
    {
        using var f = new Fixture();
        var d = Data();
        Assert.False((await Make(f, new Source(d), allowWrite: false).HandleAsync(Ctx("Config/new.json", Hex.Sha256(d)), default)).Success);
        Assert.Empty(Directory.GetFiles(f.Atm));
    }

    [Fact]
    public async Task An_unknown_folder_or_a_traversal_name_is_refused()
    {
        using var f = new Fixture();
        var d = Data();
        var h = Make(f, new Source(d));
        Assert.False((await h.HandleAsync(Ctx("Other/new.json", Hex.Sha256(d)), default)).Success);
        Assert.False((await h.HandleAsync(Ctx("Config/../new.json", Hex.Sha256(d)), default)).Success);
    }
}
