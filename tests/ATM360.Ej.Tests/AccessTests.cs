using System.Security.Cryptography;
using System.Text;
using Atm360.Ej;
using Xunit;

namespace Atm360.Ej.Tests;

public class AccessChainTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    private static (EjAccessChain Chain, InMemoryEjAccessSink Sink) New() { var s = new InMemoryEjAccessSink(); return (new EjAccessChain(s, Key, TimeProvider.System), s); }

    [Fact]
    public async Task Rows_chain_from_genesis_and_verify()
    {
        var (c, s) = New();
        await c.AppendAsync(new("sam", "Download", 1, "Disputed withdrawal case 123", "10.0.0.1"), default);
        await c.AppendAsync(new("sam", "List", null, null, null), default);
        Assert.Equal(EjAccessChain.Genesis, s.Rows[0].PreviousHash);
        Assert.Equal(s.Rows[0].RowHash, s.Rows[1].PreviousHash);
        Assert.True(EjAccessChain.Verify(s.Rows, Key).Ok);
    }

    [Fact]
    public async Task A_changed_or_removed_row_is_found()
    {
        var (c, s) = New();
        for (var i = 0; i < 3; i++) { await c.AppendAsync(new("sam", "Download", 1, "Reason number " + i, null), default); }
        var rows = s.Rows.ToList();
        var edited = rows.ToList();
        edited[1] = rows[1] with { Entry = rows[1].Entry with { Reason = "Something else entirely" } };
        Assert.Equal(2, EjAccessChain.Verify(edited, Key).BadSeq);
        Assert.Equal(3, EjAccessChain.Verify([rows[0], rows[2]], Key).BadSeq);   // reported at the row after the gap
        Assert.False(EjAccessChain.Verify(rows, RandomNumberGenerator.GetBytes(32)).Ok);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("   ab  ")]
    public async Task A_download_without_a_real_reason_is_refused_and_nothing_is_written(string? reason)
    {
        var (c, s) = New();
        await Assert.ThrowsAsync<ArgumentException>(() => c.AppendAsync(new("sam", "Download", 1, reason, null), default));
        Assert.Empty(s.Rows);
    }

    [Fact]
    public async Task Unknown_actions_and_over_long_reasons_are_refused()
    {
        var (c, _) = New();
        await Assert.ThrowsAsync<ArgumentException>(() => c.AppendAsync(new("sam", "Delete", 1, "reason ok", null), default));
        await Assert.ThrowsAsync<ArgumentException>(() => c.AppendAsync(new("sam", "Download", 1, new string('x', 301), null), default));
    }

    [Fact]
    public async Task Concurrent_writers_each_get_a_row_and_the_chain_stays_valid()
    {
        var (c, s) = New();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => c.AppendAsync(new("sam", "Download", 1, "Reason number " + i, null), default)));
        Assert.Equal(20, s.Rows.Count);
        Assert.True(EjAccessChain.Verify(s.Rows, Key).Ok);
    }
}

public class ContentReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ej-read").FullName;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly EjSource _src = new("Journal", "EJ.log");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private async Task<(EjContentReader Reader, EncryptedBlobStore Blobs, InMemoryEjBatchIndex Index)> SeedAsync(params long[] sequences)
    {
        var blobs = new EncryptedBlobStore(_dir, new StaticKeyProvider("k1", _key));
        var index = new InMemoryEjBatchIndex();
        var ingest = new EjIngest(blobs, TimeProvider.System, index);
        long offset = 0;
        foreach (var n in sequences)
        {
            var data = Encoding.Latin1.GetBytes($"line {n}\n");
            Assert.Equal(EjAckOutcome.Accepted, (await ingest.AcceptAsync("ATM001", new EjBatch(_src, 1, n, offset, offset + data.Length, data, Hashing.Sha256(data), true, false), default)).Outcome);
            offset += data.Length;
        }

        return (new EjContentReader(blobs, index), blobs, index);
    }

    [Fact]
    public async Task A_range_is_returned_in_order_and_flags_a_gap()
    {
        var (r, _, _) = await SeedAsync(1, 2, 4);
        var plan = await r.PlanAsync("ATM001", _src, 1, 10, 1_000_000, default);
        Assert.Equal(EjPlanOutcome.Ok, plan.Outcome);
        Assert.Equal([(3L, 3L)], plan.Gaps);
        Assert.True(plan.AllMasked);
        Assert.Equal("line 1\nline 2\nline 4\n", Encoding.Latin1.GetString(r.Read(plan, 1_000_000)!));
    }

    [Fact]
    public async Task Another_terminal_source_or_empty_range_is_not_found()
    {
        var (r, _, _) = await SeedAsync(1, 2);
        Assert.Equal(EjPlanOutcome.NotFound, (await r.PlanAsync("ATM002", _src, 1, 10, 1000, default)).Outcome);
        Assert.Equal(EjPlanOutcome.NotFound, (await r.PlanAsync("ATM001", new("Journal", "Other.log"), 1, 10, 1000, default)).Outcome);
        Assert.Equal(EjPlanOutcome.NotFound, (await r.PlanAsync("ATM001", _src, 50, 60, 1000, default)).Outcome);
    }

    [Fact]
    public async Task A_range_over_the_size_limit_is_refused_before_anything_is_decrypted()
    {
        var (r, _, _) = await SeedAsync(1, 2, 3);
        Assert.Equal(EjPlanOutcome.TooLarge, (await r.PlanAsync("ATM001", _src, 1, 3, 10, default)).Outcome);
    }

    [Fact]
    public async Task A_damaged_or_missing_blob_fails_the_whole_read()
    {
        var (r, blobs, _) = await SeedAsync(1, 2);
        var plan = await r.PlanAsync("ATM001", _src, 1, 2, 1000, default);
        var path = blobs.PathFor(plan.Batches[1].BlobId);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        Assert.Null(r.Read(plan, 1000));
        File.Delete(path);
        Assert.Null(r.Read(plan, 1000));
    }
}
