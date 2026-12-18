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
