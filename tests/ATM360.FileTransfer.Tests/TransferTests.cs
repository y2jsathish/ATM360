using System.Security.Cryptography;
using Atm360.FileTransfer;

namespace Atm360.FileTransfer.Tests;

public sealed class Fixture : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("atm360-ft-").FullName;

    public string Atm => Path.Combine(Dir, "atm");

    public string Server => Path.Combine(Dir, "server");

    public Fixture()
    {
        Directory.CreateDirectory(Atm);
        Directory.CreateDirectory(Server);
    }

    private readonly List<IDisposable> _owned = [];

    public TransferHost Host(long max)
    {
        var h = new TransferHost(Server, max);
        _owned.Add(h);
        return h;
    }

    public void Dispose()
    {
        foreach (var o in _owned)
        {
            o.Dispose();   // open partial files would block the delete on Windows
        }

        Directory.Delete(Dir, true);
    }

    public static byte[] Bytes(int n, int seed = 1)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    public TransferPolicy Policy(bool overwrite = false, long max = 10_000_000, long free = long.MaxValue) =>
        new([new TransferRoot("logs", Atm, true, true, max, overwrite)], 0, new FixedDisk(free));

    public static TransferOptions Options(long bps = 0, int chunk = 1000, int attempts = 4, Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new() { ChunkSize = chunk, MaxAttempts = attempts, BytesPerSecond = bps, Delay = delay ?? ((_, _) => Task.CompletedTask) };
}

public sealed class FixedDisk(long free) : IDiskSpace
{
    public long FreeBytes(string path) => free;
}

public class PolicyTests
{
    [Theory]
    [InlineData("../x.log")]
    [InlineData("/etc/passwd")]
    [InlineData("a/../../x")]
    [InlineData("C:\\x.log")]
    public void Paths_outside_the_root_are_refused(string name)
    {
        using var f = new Fixture();
        Assert.False(f.Policy().Authorize("logs", name, TransferDirection.AtmToServer, 10).Allowed);
    }

    [Fact]
    public void Unknown_root_and_wrong_direction_are_refused()
    {
        using var f = new Fixture();
        Assert.False(f.Policy().Authorize("other", "a.log", TransferDirection.AtmToServer, 1).Allowed);
        var readOnly = new TransferPolicy([new TransferRoot("logs", f.Atm, true, false, 1000)], 0, new FixedDisk(long.MaxValue));
        Assert.False(readOnly.Authorize("logs", "a.log", TransferDirection.ServerToAtm, 1).Allowed);
    }

    [Fact]
    public void Size_limit_free_space_and_executables_are_enforced_for_a_push()
    {
        using var f = new Fixture();
        Assert.False(f.Policy(max: 100).Authorize("logs", "a.log", TransferDirection.ServerToAtm, 101).Allowed);
        Assert.False(f.Policy(free: 50).Authorize("logs", "a.log", TransferDirection.ServerToAtm, 100).Allowed);
        Assert.False(f.Policy().Authorize("logs", "tool.exe", TransferDirection.ServerToAtm, 100).Allowed);
        Assert.True(f.Policy().Authorize("logs", "tool.exe", TransferDirection.ServerToAtm, 100, executableApproved: true).Allowed);
    }

    [Fact]
    public void Overwrite_needs_both_the_root_setting_and_the_approval()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Atm, "a.cfg"), "old");
        Assert.False(f.Policy(overwrite: true).Authorize("logs", "a.cfg", TransferDirection.ServerToAtm, 3).Allowed);
        Assert.False(f.Policy(overwrite: false).Authorize("logs", "a.cfg", TransferDirection.ServerToAtm, 3, overwriteApproved: true).Allowed);
        Assert.True(f.Policy(overwrite: true).Authorize("logs", "a.cfg", TransferDirection.ServerToAtm, 3, overwriteApproved: true).Allowed);
    }
}

public class ChunkWriterTests
{
    [Fact]
    public async Task A_file_arrives_intact_and_the_part_file_is_gone()
    {
        using var f = new Fixture();
        var data = Fixture.Bytes(2500);
        var target = Path.Combine(f.Server, "t");
        using var w = new ChunkWriter(target, data.Length, 1000);
        foreach (var off in new[] { 0, 1000, 2000 })
        {
            var part = data.AsMemory(off, Math.Min(1000, data.Length - off));
            Assert.Equal(ChunkOutcome.Accepted, (await w.WriteAsync(off, part, Hex.Sha256(part.Span), default)).Outcome);
        }

        var r = await w.CompleteAsync(Hex.Sha256(data), false, default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task A_damaged_chunk_and_a_wrong_whole_file_hash_are_both_caught()
    {
        using var f = new Fixture();
        var data = Fixture.Bytes(1000);
        using var w = new ChunkWriter(Path.Combine(f.Server, "t"), 1000, 1000);
        Assert.Equal(ChunkOutcome.HashMismatch, (await w.WriteAsync(0, data, Hex.Sha256(Fixture.Bytes(1000, 9)), default)).Outcome);
        await w.WriteAsync(0, data, Hex.Sha256(data), default);
        var r = await w.CompleteAsync(Hex.Sha256(Fixture.Bytes(1000, 9)), false, default);
        Assert.False(r.Ok);
        Assert.False(File.Exists(Path.Combine(f.Server, "t")));   // never published
    }

    [Fact]
    public async Task Duplicates_are_harmless_and_gaps_are_rejected_with_the_resume_point()
    {
        using var f = new Fixture();
        var data = Fixture.Bytes(2000);
        using var w = new ChunkWriter(Path.Combine(f.Server, "t"), 2000, 1000);
        var c0 = data.AsMemory(0, 1000);
        await w.WriteAsync(0, c0, Hex.Sha256(c0.Span), default);
        Assert.Equal(ChunkOutcome.Duplicate, (await w.WriteAsync(0, c0, Hex.Sha256(c0.Span), default)).Outcome);
        var c1 = data.AsMemory(1000, 1000);
        var gap = await new Func<Task<ChunkAck>>(async () => await w.WriteAsync(1500, c1, Hex.Sha256(c1.Span), default))();
        Assert.Equal(ChunkOutcome.WrongOffset, gap.Outcome);
        Assert.Equal(1000, gap.ConfirmedOffset);
        var other = Fixture.Bytes(1000, 5);
        Assert.Equal(ChunkOutcome.WrongOffset, (await w.WriteAsync(0, other, Hex.Sha256(other), default)).Outcome);   // same offset, different bytes
    }

    [Fact]
    public async Task Reopening_after_a_crash_cuts_back_to_a_whole_chunk()
    {
        using var f = new Fixture();
        var target = Path.Combine(f.Server, "t");
        await File.WriteAllBytesAsync(target + ".part", Fixture.Bytes(1500));
        using var w = new ChunkWriter(target, 3000, 1000);
        Assert.Equal(1000, w.ConfirmedOffset);
        w.Dispose();
        await File.WriteAllBytesAsync(target + ".part", Fixture.Bytes(3000));   // a complete file is kept as it is
        using var whole = new ChunkWriter(target, 3000, 1000);
        Assert.Equal(3000, whole.ConfirmedOffset);
    }

    [Fact]
    public async Task Overwrite_keeps_a_backup_and_is_refused_unless_allowed()
    {
        using var f = new Fixture();
        var target = Path.Combine(f.Server, "t");
        await File.WriteAllTextAsync(target, "old");
        var data = Fixture.Bytes(10);
        using var w = new ChunkWriter(target, 10, 1000);
        await w.WriteAsync(0, data, Hex.Sha256(data), default);
        Assert.False((await w.CompleteAsync(Hex.Sha256(data), false, default)).Ok);
        Assert.Equal("old", await File.ReadAllTextAsync(target));
        var r = await w.CompleteAsync(Hex.Sha256(data), true, default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal("old", await File.ReadAllTextAsync(target + ".bak"));
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
    }
}

public class ThrottleTests
{
    [Fact]
    public void Waits_are_spread_to_the_rate()
    {
        var t = new Throttle(1000);
        var now = DateTimeOffset.UnixEpoch;
        Assert.Equal(TimeSpan.Zero, t.Reserve(1000, now));
        Assert.Equal(TimeSpan.FromSeconds(1), t.Reserve(1000, now));
        Assert.Equal(TimeSpan.FromSeconds(2), t.Reserve(500, now));
        Assert.Equal(TimeSpan.Zero, new Throttle(0).Reserve(1_000_000, now));
    }
}

public class RunnerTests
{
    private static async Task<(TransferOutcome Out, byte[] Data, TransferHost Host, Guid Id)> Upload(Fixture f, IUploadChannel? wrap = null, TransferOptions? opt = null, CancellationToken ct = default, byte[]? data = null)
    {
        data ??= Fixture.Bytes(5500);
        await File.WriteAllBytesAsync(Path.Combine(f.Atm, "a.log"), data);
        var host = f.Host(1_000_000);
        var id = Guid.NewGuid();
        var runner = new TransferRunner(f.Policy(), opt ?? Fixture.Options());
        var o = await runner.UploadAsync(id, "logs", "a.log", wrap ?? host, null, ct);
        return (o, data, host, id);
    }

    private sealed class Flaky(IUploadChannel inner, int failOnChunk, int times) : IUploadChannel
    {
        private int _chunks;
        private int _failed;

        public Task<long> BeginAsync(Guid id, long size, int chunk, string sha, CancellationToken ct) => inner.BeginAsync(id, size, chunk, sha, ct);

        public Task<CompleteResult> CompleteAsync(Guid id, CancellationToken ct) => inner.CompleteAsync(id, ct);

        public Task<ChunkAck> SendChunkAsync(Guid id, long offset, ReadOnlyMemory<byte> data, string sha, CancellationToken ct)
        {
            if (++_chunks >= failOnChunk && _failed++ < times)
            {
                throw new HttpRequestException("connection lost");
            }

            return inner.SendChunkAsync(id, offset, data, sha, ct);
        }
    }

    [Fact]
    public async Task Upload_delivers_the_exact_bytes_and_leaves_the_source_alone()
    {
        using var f = new Fixture();
        var (o, data, host, id) = await Upload(f);
        Assert.True(o.Ok, o.Error);
        Assert.Equal(data, await File.ReadAllBytesAsync(host.PathFor(id)));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(f.Atm, "a.log")));
    }

    [Fact]
    public async Task An_interrupted_upload_resumes_from_the_confirmed_offset_without_resending()
    {
        using var f = new Fixture();
        var host = f.Host(1_000_000);
        var flaky = new Flaky(host, failOnChunk: 4, times: 1);
        var (o, data, _, id) = await Upload(f, flaky);
        Assert.True(o.Ok, o.Error);
        Assert.Equal(1, o.Retries);
        Assert.Equal(data.Length, o.BytesSent);   // 5500 bytes sent once in total
    }

    [Fact]
    public async Task Retries_back_off_and_stop_at_the_limit()
    {
        using var f = new Fixture();
        var delays = new List<TimeSpan>();
        var opt = new TransferOptions { ChunkSize = 1000, MaxAttempts = 3, RetryBase = TimeSpan.FromSeconds(2), Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; } };
        var host = f.Host(1_000_000);
        var (o, _, _, _) = await Upload(f, new Flaky(host, 1, 99), opt);
        Assert.False(o.Ok);
        Assert.Contains("Gave up after 3", o.Error);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
    }

    [Fact]
    public async Task Cancellation_stops_the_upload_and_reports_it()
    {
        using var f = new Fixture();
        using var cts = new CancellationTokenSource();
        var host = f.Host(1_000_000);
        var cancelling = new CancelAfter(host, cts, 2);
        var (o, _, _, _) = await Upload(f, cancelling, ct: cts.Token);
        Assert.True(o.Canceled);
        Assert.False(o.Ok);
    }

    private sealed class CancelAfter(IUploadChannel inner, CancellationTokenSource cts, int n) : IUploadChannel
    {
        private int _c;

        public Task<long> BeginAsync(Guid id, long size, int chunk, string sha, CancellationToken ct) => inner.BeginAsync(id, size, chunk, sha, ct);

        public Task<CompleteResult> CompleteAsync(Guid id, CancellationToken ct) => inner.CompleteAsync(id, ct);

        public Task<ChunkAck> SendChunkAsync(Guid id, long offset, ReadOnlyMemory<byte> data, string sha, CancellationToken ct)
        {
            if (++_c == n)
            {
                cts.Cancel();
            }

            return inner.SendChunkAsync(id, offset, data, sha, ct);
        }
    }

    [Fact]
    public async Task The_throttle_delays_the_sender()
    {
        using var f = new Fixture();
        var waited = TimeSpan.Zero;
        var opt = new TransferOptions { ChunkSize = 1000, BytesPerSecond = 1000, Time = new FrozenTime(), Delay = (d, _) => { waited += d; return Task.CompletedTask; } };
        var (o, _, _, _) = await Upload(f, opt: opt, data: Fixture.Bytes(3000));
        Assert.True(o.Ok, o.Error);
        Assert.Equal(TimeSpan.FromSeconds(3), waited);   // 0 + 1 + 2 seconds
    }

    private sealed class FrozenTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public async Task A_file_outside_the_root_is_never_opened()
    {
        using var f = new Fixture();
        var runner = new TransferRunner(f.Policy(), Fixture.Options());
        var o = await runner.UploadAsync(Guid.NewGuid(), "logs", "../server/secret", f.Host(1000), null, default);
        Assert.False(o.Ok);
        var missing = await runner.UploadAsync(Guid.NewGuid(), "logs", "nope.log", f.Host(1000), null, default);
        Assert.False(missing.Ok);
    }

    [Fact]
    public async Task The_server_refuses_a_file_over_its_limit()
    {
        using var f = new Fixture();
        await File.WriteAllBytesAsync(Path.Combine(f.Atm, "big.log"), Fixture.Bytes(5000));
        var runner = new TransferRunner(f.Policy(), Fixture.Options(attempts: 1));
        var o = await runner.UploadAsync(Guid.NewGuid(), "logs", "big.log", f.Host(100), null, default);   // a server refusal is a final failed outcome, not an exception and not a retry
        Assert.False(o.Ok);
        Assert.Contains("refused", o.Error);
        Assert.Equal(0, o.Retries);
    }

    private sealed class MemoryDownload(byte[] data, bool corrupt = false, int failFirst = 0) : IDownloadChannel
    {
        private int _fails = failFirst;

        public Task<ReadOnlyMemory<byte>> GetChunkAsync(Guid id, long offset, int length, CancellationToken ct)
        {
            if (_fails-- > 0)
            {
                throw new HttpRequestException("lost");
            }

            var b = data.AsMemory((int)offset, length).ToArray();
            if (corrupt)
            {
                b[0] ^= 0xFF;
            }

            return Task.FromResult<ReadOnlyMemory<byte>>(b);
        }
    }

    [Fact]
    public async Task Download_writes_atomically_and_resumes_after_a_failure()
    {
        using var f = new Fixture();
        var data = Fixture.Bytes(3500);
        var runner = new TransferRunner(f.Policy(), Fixture.Options());
        var o = await runner.DownloadAsync(Guid.NewGuid(), "logs", "new.cfg", data.Length, Hex.Sha256(data), false, false, new MemoryDownload(data, failFirst: 2), null, default);
        Assert.True(o.Ok, o.Error);
        Assert.Equal(2, o.Retries);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(f.Atm, "new.cfg")));
        Assert.False(File.Exists(Path.Combine(f.Atm, "new.cfg.part")));
    }

    [Fact]
    public async Task A_download_with_the_wrong_hash_is_discarded_and_nothing_is_published()
    {
        using var f = new Fixture();
        var data = Fixture.Bytes(2000);
        var runner = new TransferRunner(f.Policy(), Fixture.Options());
        var o = await runner.DownloadAsync(Guid.NewGuid(), "logs", "new.cfg", data.Length, Hex.Sha256(Fixture.Bytes(2000, 7)), false, false, new MemoryDownload(data), null, default);
        Assert.False(o.Ok);
        Assert.False(File.Exists(Path.Combine(f.Atm, "new.cfg")));
        Assert.False(File.Exists(Path.Combine(f.Atm, "new.cfg.part")));
    }

    [Fact]
    public async Task A_download_never_overwrites_or_installs_an_executable_without_approval()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Atm, "a.cfg"), "old");
        var data = Fixture.Bytes(100);
        var runner = new TransferRunner(f.Policy(overwrite: true), Fixture.Options());
        Assert.False((await runner.DownloadAsync(Guid.NewGuid(), "logs", "a.cfg", 100, Hex.Sha256(data), false, false, new MemoryDownload(data), null, default)).Ok);
        Assert.False((await runner.DownloadAsync(Guid.NewGuid(), "logs", "x.exe", 100, Hex.Sha256(data), false, false, new MemoryDownload(data), null, default)).Ok);
        Assert.Equal("old", File.ReadAllText(Path.Combine(f.Atm, "a.cfg")));
        Assert.False(File.Exists(Path.Combine(f.Atm, "x.exe")));
    }

    [Fact]
    public async Task Symlink_in_the_path_is_refused_for_upload()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var f = new Fixture();
        var outside = Directory.CreateTempSubdirectory("ft-out-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(outside, "s.txt"), "secret");
            Directory.CreateSymbolicLink(Path.Combine(f.Atm, "lnk"), outside);
            var o = await new TransferRunner(f.Policy(), Fixture.Options()).UploadAsync(Guid.NewGuid(), "logs", "lnk/s.txt", f.Host(1000), null, default);
            Assert.False(o.Ok);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }
}
