using System.Security.Cryptography;
using System.Text;
using Atm360.Ej;

namespace Atm360.Ej.Tests;

public sealed class Env : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("atm360-ej-").FullName;

    public string Ej => Path.Combine(Dir, "ej");

    public Env() => Directory.CreateDirectory(Ej);

    public void Dispose() => Directory.Delete(Dir, true);

    public EjProfile Profile(RecordBoundary b = RecordBoundary.Line, string? marker = null, bool mask = true, int maxBatch = 256 * 1024) => new()
    {
        Roots = [new EjRoot("ej", Ej, "*.jrn")],
        Boundary = b,
        RecordMarker = marker,
        MaskPan = mask,
        MaxBatchBytes = maxBatch,
        Quiet = TimeSpan.FromSeconds(60),
    };

    public string File(string name) => Path.Combine(Ej, name);

    public void Append(string name, string text) => System.IO.File.AppendAllText(File(name), text, Encoding.Latin1);

    public static EjSource Src(string name) => new("ej", name);
}

public class MaskerTests
{
    [Fact]
    public void Card_numbers_are_masked_except_the_last_four_and_length_is_kept()
    {
        var s = PanMasker.Mask("PAN 4111 1111 1111 1111 OK", out var n);
        Assert.Equal(1, n);
        Assert.Equal("PAN **** **** **** 1111 OK", s);
        Assert.Equal("5500000000000004".Length, PanMasker.Mask("5500000000000004", out _).Length);
    }

    [Fact]
    public void Numbers_that_are_not_cards_are_left_alone()
    {
        Assert.Equal("ref 1234567890123456 end", PanMasker.Mask("ref 1234567890123456 end", out var n));   // fails the check digit
        Assert.Equal(0, n);
        Assert.Equal("amount 0000000012345", PanMasker.Mask("amount 0000000012345", out _));
    }
}

public class TailerTests
{
    private static EjCheckpoint Start(string name) => EjCheckpoint.Start(Env.Src(name));

    [Fact]
    public void Only_complete_lines_are_returned_and_the_partial_tail_waits()
    {
        using var e = new Env();
        e.Append("a.jrn", "line one\nline two\nline thr");
        var r = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), Start("a.jrn"), flushTail: false);
        Assert.Equal("line one\nline two\n", Encoding.Latin1.GetString(r.Batch!.Data));
        Assert.Equal(18, r.Next.Offset);

        e.Append("a.jrn", "ee\n");
        var r2 = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), r.Next, false);
        Assert.Equal("line three\n", Encoding.Latin1.GetString(r2.Batch!.Data));
        Assert.Equal(2, r2.Batch.Sequence);
        Assert.Equal(18, r2.Batch.StartOffset);
    }

    [Fact]
    public void A_quiet_file_gives_up_its_last_unterminated_record()
    {
        using var e = new Env();
        e.Append("a.jrn", "done\nlast without newline");
        var held = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), Start("a.jrn"), false);
        var flushed = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), held.Next, true);
        Assert.Equal("last without newline", Encoding.Latin1.GetString(flushed.Batch!.Data));
    }

    [Fact]
    public void Marker_records_hold_back_the_last_unfinished_record()
    {
        using var e = new Env();
        var p = e.Profile(RecordBoundary.Marker, "TXN START");
        e.Append("a.jrn", "TXN START 1\nitem\nTXN END\nTXN START 2\nitem2\n");
        var r = EjTailer.ReadNext(e.File("a.jrn"), p, Start("a.jrn"), false);
        Assert.Equal("TXN START 1\nitem\nTXN END\n", Encoding.Latin1.GetString(r.Batch!.Data));   // record 2 may still be growing
        Assert.Null(EjTailer.ReadNext(e.File("a.jrn"), p, r.Next, false).Batch);
        e.Append("a.jrn", "TXN START 3\n");
        var r2 = EjTailer.ReadNext(e.File("a.jrn"), p, r.Next, false);
        Assert.Equal("TXN START 2\nitem2\n", Encoding.Latin1.GetString(r2.Batch!.Data));
    }

    [Fact]
    public void Truncation_and_replacement_are_detected_as_rotation_and_collection_restarts()
    {
        using var e = new Env();
        e.Append("a.jrn", new string('x', 300) + "\nsecond\n");
        var r = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), Start("a.jrn"), false);
        Assert.False(r.Rotated);

        File.WriteAllText(e.File("a.jrn"), "brand new journal\n");   // same name, new content, shorter
        var r2 = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), r.Next, false);
        Assert.True(r2.Rotated);
        Assert.Equal(2, r2.Batch!.Epoch);
        Assert.Equal(0, r2.Batch.StartOffset);
        Assert.Equal(2, r2.Batch.Sequence);   // the sequence carries on across the rotation

        File.WriteAllText(e.File("a.jrn"), "different journal that is much longer than the previous one so the length alone does not reveal it\nmore\n");
        var r3 = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), r2.Next, false);
        Assert.True(r3.Rotated);   // longer than before, but its first bytes changed
    }

    [Fact]
    public void Masking_is_applied_to_the_batch_and_flagged_but_never_to_the_source()
    {
        using var e = new Env();
        e.Append("a.jrn", "CARD 4111111111111111 APPROVED\n");
        var r = EjTailer.ReadNext(e.File("a.jrn"), e.Profile(), Start("a.jrn"), false);
        Assert.True(r.Batch!.Masked);
        Assert.Equal("CARD ************1111 APPROVED\n", Encoding.Latin1.GetString(r.Batch.Data));
        Assert.Contains("4111111111111111", File.ReadAllText(e.File("a.jrn")));
        Assert.False(EjTailer.ReadNext(e.File("a.jrn"), e.Profile(mask: false), Start("a.jrn"), false).Batch!.Masked);
    }

    [Fact]
    public void Large_backlogs_are_cut_at_a_record_boundary_within_the_batch_size()
    {
        using var e = new Env();
        e.Append("a.jrn", string.Concat(Enumerable.Range(0, 50).Select(i => $"record {i:D3}\n")));
        var p = e.Profile(maxBatch: 100);
        var r = EjTailer.ReadNext(e.File("a.jrn"), p, Start("a.jrn"), false);
        Assert.True(r.Batch!.Data.Length <= 100);
        Assert.EndsWith("\n", Encoding.Latin1.GetString(r.Batch.Data));
    }
}

public class CollectorTests
{
    private static (EjCollector Collector, FileBatchSpool Spool, InMemoryCheckpointStore Cp) Make(Env e, EjProfile? p = null, long spoolMax = 10_000_000, FakeClock? clock = null)
    {
        var cp = new InMemoryCheckpointStore();
        var spool = new FileBatchSpool(Path.Combine(e.Dir, "spool"), spoolMax);
        return (new EjCollector(p ?? e.Profile(), cp, spool, clock ?? new FakeClock()), spool, cp);
    }

    [Fact]
    public void Discovery_ignores_other_patterns_and_never_touches_the_source()
    {
        using var e = new Env();
        e.Append("a.jrn", "one\n");
        e.Append("notes.txt", "ignore\n");
        var before = File.ReadAllBytes(e.File("a.jrn"));
        var (c, spool, _) = Make(e);
        var res = c.CollectOnce();
        Assert.Equal(1, res.FilesSeen);
        Assert.Equal(1, res.Batches);
        Assert.Equal(before, File.ReadAllBytes(e.File("a.jrn")));
        Assert.True(File.Exists(e.File("notes.txt")));
        Assert.Single(spool.Pending());
    }

    [Fact]
    public void A_second_pass_collects_only_what_was_added()
    {
        using var e = new Env();
        e.Append("a.jrn", "one\ntwo\n");
        var (c, spool, _) = Make(e);
        c.CollectOnce();
        Assert.Equal(0, c.CollectOnce().Batches);
        e.Append("a.jrn", "three\n");
        Assert.Equal(1, c.CollectOnce().Batches);
        Assert.Equal([1L, 2L], spool.Pending().Select(b => b.Sequence));
    }

    [Fact]
    public void Checkpoints_survive_an_agent_restart()
    {
        using var e = new Env();
        e.Append("a.jrn", "one\n");
        var cpFile = Path.Combine(e.Dir, "cp.json");
        var spool = new FileBatchSpool(Path.Combine(e.Dir, "spool"), 10_000_000);
        new EjCollector(e.Profile(), new FileCheckpointStore(cpFile), spool, new FakeClock()).CollectOnce();
        e.Append("a.jrn", "two\n");
        var again = new EjCollector(e.Profile(), new FileCheckpointStore(cpFile), spool, new FakeClock()).CollectOnce();   // a new process
        Assert.Equal(1, again.Batches);
        Assert.Equal([1L, 2L], spool.Pending().Select(b => b.Sequence));
    }

    [Fact]
    public void Rotation_is_counted_and_new_content_is_collected()
    {
        using var e = new Env();
        e.Append("a.jrn", new string('x', 400) + "\n");
        var (c, spool, _) = Make(e);
        c.CollectOnce();
        File.WriteAllText(e.File("a.jrn"), "fresh\n");
        var r = c.CollectOnce();
        Assert.Equal(1, r.Rotations);
        Assert.Equal(2, spool.Pending().Last().Epoch);
    }

    [Fact]
    public void The_spool_keeps_batches_while_offline_and_drops_the_oldest_over_its_cap()
    {
        using var e = new Env();
        var p = e.Profile(maxBatch: 60);
        e.Append("a.jrn", string.Concat(Enumerable.Range(0, 40).Select(i => $"record {i:D3}\n")));
        var (c, spool, _) = Make(e, p, spoolMax: 600);
        c.CollectOnce();
        Assert.True(spool.Bytes <= 600);
        Assert.True(spool.Dropped > 0);
        Assert.True(spool.Pending().Count > 0);
    }

    [Fact]
    public void A_damaged_spool_file_is_set_aside_not_sent()
    {
        using var e = new Env();
        e.Append("a.jrn", "one\n");
        var (c, spool, _) = Make(e);
        c.CollectOnce();
        var file = Directory.EnumerateFiles(Path.Combine(e.Dir, "spool"), "*.ejb").Single();
        var bytes = File.ReadAllBytes(file);
        bytes[^2] ^= 0xFF;
        File.WriteAllBytes(file, bytes);
        Assert.Empty(spool.Pending());
        Assert.True(File.Exists(file + ".bad"));
    }
}

public sealed class FakeClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;
}

public class UploadTests
{
    private sealed class Rig : IDisposable
    {
        public Env E { get; } = new();

        public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);

        public EjIngest Ingest { get; }

        public DirectChannel Channel { get; }

        public FileBatchSpool Spool { get; }

        public EjCollector Collector { get; }

        public Rig()
        {
            var keys = new StaticKeyProvider("k1", Key);
            Ingest = new EjIngest(new EncryptedBlobStore(Path.Combine(E.Dir, "repo"), keys), TimeProvider.System);
            Channel = new DirectChannel(Ingest, "ATM001");
            Spool = new FileBatchSpool(Path.Combine(E.Dir, "spool"), 10_000_000);
            Collector = new EjCollector(E.Profile(), new InMemoryCheckpointStore(), Spool, new FakeClock());
        }

        public EjUploader Uploader(int attempts = 3, List<TimeSpan>? delays = null) =>
            new(Spool, Channel, new EjOptions { MaxAttempts = attempts, Delay = (d, _) => { delays?.Add(d); return Task.CompletedTask; } });

        public void Dispose() => E.Dispose();
    }

    [Fact]
    public async Task Delivered_batches_are_stored_in_order_and_leave_the_spool_but_not_the_source()
    {
        using var r = new Rig();
        r.E.Append("a.jrn", "one\ntwo\n");
        r.Collector.CollectOnce();
        r.E.Append("a.jrn", "three\n");
        r.Collector.CollectOnce();
        var res = await r.Uploader().PumpAsync(default);
        Assert.Equal(2, res.Sent);
        Assert.Empty(r.Spool.Pending());
        Assert.Equal([1L, 2L], r.Ingest.Stored.Select(s => s.Sequence));
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(r.E.File("a.jrn")));
    }

    [Fact]
    public async Task A_connection_loss_keeps_the_batch_and_the_next_pass_sends_it_without_duplicates()
    {
        using var r = new Rig();
        r.E.Append("a.jrn", "one\n");
        r.Collector.CollectOnce();
        r.Channel.FailWhen = _ => true;
        var delays = new List<TimeSpan>();
        var fail = await r.Uploader(attempts: 3, delays).PumpAsync(default);
        Assert.NotNull(fail.Error);
        Assert.Equal(2, delays.Count);   // backed off between the three tries
        Assert.Single(r.Spool.Pending());
        Assert.Empty(r.Ingest.Stored);

        r.Channel.FailWhen = null;
        Assert.Equal(1, (await r.Uploader().PumpAsync(default)).Sent);
        Assert.Single(r.Ingest.Stored);
    }

    [Fact]
    public async Task A_lost_acknowledgement_makes_the_resend_a_duplicate_that_is_stored_once()
    {
        using var r = new Rig();
        r.E.Append("a.jrn", "one\n");
        r.Collector.CollectOnce();
        var batch = r.Spool.Pending().Single();
        r.Ingest.Accept("ATM001", batch);   // the server got it, but the agent never heard back
        var res = await r.Uploader().PumpAsync(default);
        Assert.Equal(1, res.Duplicates);
        Assert.Single(r.Ingest.Stored);
    }

    [Fact]
    public async Task A_batch_damaged_in_transit_is_refused_and_retried()
    {
        using var r = new Rig();
        r.E.Append("a.jrn", "one\n");
        r.Collector.CollectOnce();
        var first = true;
        r.Channel.Tamper = b =>
        {
            if (!first)
            {
                return b;
            }

            first = false;
            var d = b.Data.ToArray();
            d[0] ^= 0xFF;
            return b with { Data = d };
        };
        var res = await r.Uploader().PumpAsync(default);
        Assert.Equal(1, res.Sent);
        Assert.Equal("one\n", Encoding.Latin1.GetString(new EncryptedBlobStore(Path.Combine(r.E.Dir, "repo"), new StaticKeyProvider("k1", r.Key)).Read(r.Ingest.Stored.Single().BlobId)!));
    }

    [Fact]
    public async Task A_dropped_batch_shows_up_as_a_gap_on_the_server()
    {
        using var r = new Rig();
        var src = Env.Src("a.jrn");
        EjBatch B(long seq) { var d = Encoding.Latin1.GetBytes($"r{seq}\n"); return new EjBatch(src, 1, seq, 0, d.Length, d, Hashing.Sha256(d), false, false); }
        r.Ingest.Accept("ATM001", B(1));
        var ack = r.Ingest.Accept("ATM001", B(4));
        Assert.True(ack.GapBefore);
        Assert.Equal((2L, 3L), (r.Ingest.Gaps.Single().From, r.Ingest.Gaps.Single().To));
        Assert.Equal(EjAckOutcome.Duplicate, r.Ingest.Accept("ATM001", B(3)).Outcome);   // older than what is stored
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Backpressure_from_the_server_makes_the_sender_wait()
    {
        using var r = new Rig();
        r.Ingest.SlowDown = TimeSpan.FromSeconds(7);
        r.E.Append("a.jrn", "one\n");
        r.Collector.CollectOnce();
        var delays = new List<TimeSpan>();
        await r.Uploader(delays: delays).PumpAsync(default);
        Assert.Contains(TimeSpan.FromSeconds(7), delays);
    }

    [Fact]
    public void Two_terminals_with_the_same_file_name_do_not_collide()
    {
        using var r = new Rig();
        var d = Encoding.Latin1.GetBytes("x\n");
        var b = new EjBatch(Env.Src("a.jrn"), 1, 1, 0, 2, d, Hashing.Sha256(d), false, false);
        Assert.Equal(EjAckOutcome.Accepted, r.Ingest.Accept("ATM001", b).Outcome);
        Assert.Equal(EjAckOutcome.Accepted, r.Ingest.Accept("ATM002", b).Outcome);
    }
}

public sealed class BlobStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("atm360-blob-").FullName;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Content_is_encrypted_at_rest_and_round_trips()
    {
        var store = new EncryptedBlobStore(_dir, new StaticKeyProvider("k1", _key));
        var plain = Encoding.UTF8.GetBytes("TRANSACTION 123 secret journal text");
        store.Write("ATM001/a/1/1", plain, out var kid);
        Assert.Equal("k1", kid);
        Assert.DoesNotContain("secret journal", Encoding.UTF8.GetString(File.ReadAllBytes(store.PathFor("ATM001/a/1/1"))));
        Assert.Equal(plain, store.Read("ATM001/a/1/1"));
    }

    [Fact]
    public void Tampering_a_swapped_file_a_wrong_key_and_a_missing_blob_all_read_as_nothing()
    {
        var store = new EncryptedBlobStore(_dir, new StaticKeyProvider("k1", _key));
        store.Write("id/1", Encoding.UTF8.GetBytes("one"), out _);
        store.Write("id/2", Encoding.UTF8.GetBytes("two"), out _);
        var path = store.PathFor("id/1");
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Null(store.Read("id/1"));
        File.Copy(store.PathFor("id/2"), store.PathFor("id/1"), overwrite: true);   // a valid blob under another id
        Assert.Null(store.Read("id/1"));
        Assert.Null(new EncryptedBlobStore(_dir, new StaticKeyProvider("k1", RandomNumberGenerator.GetBytes(32))).Read("id/2"));
        Assert.Null(store.Read("nope"));
    }

    [Fact]
    public void Two_writes_of_the_same_text_differ_on_disk()
    {
        var store = new EncryptedBlobStore(_dir, new StaticKeyProvider("k1", _key));
        store.Write("a", Encoding.UTF8.GetBytes("same"), out _);
        store.Write("b", Encoding.UTF8.GetBytes("same"), out _);
        Assert.NotEqual(File.ReadAllBytes(store.PathFor("a")), File.ReadAllBytes(store.PathFor("b")));
    }
}

public sealed class DirectChannel(EjIngest ingest, string terminalId) : IEjChannel
{
    public Func<EjBatch, EjBatch>? Tamper { get; set; }

    public Func<int, bool>? FailWhen { get; set; }

    private int _calls;

    public Task<EjAck> SendAsync(EjBatch batch, CancellationToken ct)
    {
        _calls++;
        if (FailWhen?.Invoke(_calls) == true)
        {
            throw new HttpRequestException("connection lost");
        }

        return Task.FromResult(ingest.Accept(terminalId, Tamper?.Invoke(batch) ?? batch));
    }
}

public class KeyCustodyTests
{
    private sealed class Xor : IKeyProtector
    {
        public byte[] Protect(byte[] d) => [.. d.Select(b => (byte)(b ^ 0x5A))];

        public byte[]? Unprotect(byte[] d) => [.. d.Select(b => (byte)(b ^ 0x5A))];
    }

    private sealed class Refuse : IKeyProtector
    {
        public byte[] Protect(byte[] d) => d;

        public byte[]? Unprotect(byte[] d) => null;
    }

    private static string Dir() => Path.Combine(Path.GetTempPath(), "ejk-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_key_is_created_once_stored_wrapped_and_stable_across_restarts()
    {
        var d = Dir();
        try
        {
            var a = new ProtectedFileKeyProvider(d, new Xor(), "ej-1");
            var k = a.GetKey("ej-1")!;
            Assert.Equal(32, k.Length);
            Assert.NotEqual(k, File.ReadAllBytes(Path.Combine(d, "ej-1.ejkey")));   // never on disk in the clear
            Assert.Equal(k, new ProtectedFileKeyProvider(d, new Xor(), "ej-1").GetKey("ej-1"));
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void A_key_that_cannot_be_unwrapped_is_absent_and_is_not_replaced()
    {
        var d = Dir();
        try
        {
            _ = new ProtectedFileKeyProvider(d, new Xor(), "ej-1");
            var before = File.ReadAllBytes(Path.Combine(d, "ej-1.ejkey"));
            var p = new ProtectedFileKeyProvider(d, new Refuse(), "ej-1");
            Assert.Null(p.GetKey("ej-1"));
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(d, "ej-1.ejkey")));
        }
        finally { Directory.Delete(d, true); }
    }

    [Theory]
    [InlineData("../x")] [InlineData("a b")] [InlineData("")]
    public void Key_ids_cannot_escape_the_key_directory(string id)
    {
        var d = Dir();
        try
        {
            Assert.Null(new ProtectedFileKeyProvider(d, new Xor(), "ej-1").GetKey(id));
            Assert.Throws<ArgumentException>(() => new ProtectedFileKeyProvider(d, new Xor(), id));
        }
        finally { Directory.Delete(d, true); }
    }
}

public class IndexedIngestTests
{
    private static EjBatch B(long seq, string text = "x")
    {
        var d = System.Text.Encoding.UTF8.GetBytes(text + seq);
        return new EjBatch(new EjSource("EJ1", "j.txt"), 1, seq, 0, d.Length, d, Hashing.Sha256(d), true, false);
    }

    private static (EjIngest Ingest, InMemoryEjBatchIndex Index, string Dir) Make()
    {
        var dir = Path.Combine(Path.GetTempPath(), "eji-" + Guid.NewGuid().ToString("N"));
        var idx = new InMemoryEjBatchIndex();
        return (new EjIngest(new EncryptedBlobStore(dir, new StaticKeyProvider("k1", new byte[32])), TimeProvider.System, idx), idx, dir);
    }

    [Fact]
    public async Task State_lives_in_the_index_so_a_new_ingest_instance_still_rejects_duplicates_and_flags_gaps()
    {
        var (a, idx, dir) = Make();
        try
        {
            Assert.Equal(EjAckOutcome.Accepted, (await a.AcceptAsync("ATM1", B(1), default)).Outcome);
            var b = new EjIngest(new EncryptedBlobStore(dir, new StaticKeyProvider("k1", new byte[32])), TimeProvider.System, idx);   // a restart
            Assert.Equal(EjAckOutcome.Duplicate, (await b.AcceptAsync("ATM1", B(1), default)).Outcome);
            var gap = await b.AcceptAsync("ATM1", B(4), default);
            Assert.Equal(EjAckOutcome.Accepted, gap.Outcome);
            Assert.True(gap.GapBefore);
            Assert.Equal(EjAckOutcome.Duplicate, (await b.AcceptAsync("ATM1", B(3), default)).Outcome);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_damaged_batch_is_refused_before_anything_is_stored()
    {
        var (a, idx, dir) = Make();
        try
        {
            var bad = B(1) with { Sha256 = new string('0', 64) };
            Assert.Equal(EjAckOutcome.Corrupt, (await a.AcceptAsync("ATM1", bad, default)).Outcome);
            Assert.Equal(0, await idx.LastSequenceAsync("ATM1", bad.Source, default));
        }
        finally { if (Directory.Exists(dir)) { Directory.Delete(dir, true); } }
    }

    [Fact]
    public async Task Two_racing_senders_store_one_copy()
    {
        var (a, _, dir) = Make();
        try
        {
            var r = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => a.AcceptAsync("ATM1", B(1), default)));
            Assert.Equal(1, r.Count(x => x.Outcome == EjAckOutcome.Accepted));
        }
        finally { Directory.Delete(dir, true); }
    }
}
