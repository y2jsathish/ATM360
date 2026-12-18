using System.Security.Cryptography;
using System.Text;

namespace Atm360.Ej;

/// <summary>Where the AES key comes from. The key is never in configuration text or the database; production uses a vault or certificate-protected key.</summary>
public interface IEjKeyProvider
{
    string CurrentKeyId { get; }

    byte[]? GetKey(string keyId);
}

public sealed class StaticKeyProvider(string keyId, byte[] key) : IEjKeyProvider
{
    public string CurrentKeyId => keyId;

    public byte[]? GetKey(string id) => id == keyId ? key : null;
}

/// <summary>
/// Encrypted file store for EJ content: AES-256-GCM, a fresh random nonce per blob, the blob id bound in as associated data so a file moved or swapped under another id
/// fails to open. Layout: "EJB1", key-id length, key id, nonce, tag, ciphertext. Writes go to a temporary file and are renamed.
/// </summary>
public sealed class EncryptedBlobStore(string directory, IEjKeyProvider keys)
{
    public string Write(string blobId, byte[] plaintext, out string keyId)
    {
        keyId = keys.CurrentKeyId;
        var key = keys.GetKey(keyId) ?? throw new InvalidOperationException("The current key is not available.");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plaintext.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plaintext, cipher, tag, Encoding.UTF8.GetBytes(blobId));
        }

        Directory.CreateDirectory(directory);
        var path = PathFor(blobId);
        var tmp = path + ".tmp";
        var kid = Encoding.UTF8.GetBytes(keyId);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write("EJB1"u8);
            fs.WriteByte((byte)kid.Length);
            fs.Write(kid);
            fs.Write(nonce);
            fs.Write(tag);
            fs.Write(cipher);
        }

        File.Move(tmp, path, overwrite: true);
        return blobId;
    }

    /// <summary>Returns the plaintext, or null if the file is missing, damaged, tampered with, under another id, or its key is not available.</summary>
    public byte[]? Read(string blobId)
    {
        var path = PathFor(blobId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var all = File.ReadAllBytes(path);
            if (all.Length < 5 + 28 || !all.AsSpan(0, 4).SequenceEqual("EJB1"u8))
            {
                return null;
            }

            var kl = all[4];
            var keyId = Encoding.UTF8.GetString(all, 5, kl);
            var key = keys.GetKey(keyId);
            if (key is null)
            {
                return null;
            }

            var o = 5 + kl;
            var nonce = all.AsSpan(o, 12);
            var tag = all.AsSpan(o + 12, 16);
            var cipher = all.AsSpan(o + 28);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(blobId));
            return plain;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
        {
            return null;
        }
    }

    public string PathFor(string blobId) => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blobId))).ToLowerInvariant() + ".ejb");
}

/// <summary>Durable per-batch index (ej.Batch). Metadata only; the content is in the encrypted blob store.</summary>
public interface IEjBatchIndex
{
    Task<long> LastSequenceAsync(string terminalId, EjSource source, CancellationToken ct);

    /// <summary>False when that sequence is already stored (a duplicate), true when it was added. Unknown terminals throw.</summary>
    Task<bool> TryAddAsync(EjStoredBatch batch, bool gapBefore, CancellationToken ct);

    /// <summary>Batches of one source with <paramref name="fromSequence"/> &lt;= sequence &lt;= <paramref name="toSequence"/>, oldest first, at most <paramref name="take"/>.</summary>
    Task<IReadOnlyList<EjStoredBatch>> ListAsync(string terminalId, EjSource source, long fromSequence, long toSequence, int take, CancellationToken ct);
}

/// <summary>One collected journal source as the portal sees it. Counts and times only; never content, never a path.</summary>
public sealed record EjSourceSummary(string TerminalId, string RootId, string SourceFileName, long Batches, long LastSequence, long Bytes, long GapBatches, DateTimeOffset LastReceivedUtc);

public interface IEjCatalog
{
    Task<IReadOnlyList<EjSourceSummary>> ListSourcesAsync(string? terminalId, int take, CancellationToken ct);
}

public sealed class InMemoryEjBatchIndex : IEjBatchIndex
{
    private readonly Dictionary<string, long> _last = [];
    private readonly List<EjStoredBatch> _batches = [];
    private readonly Lock _gate = new();

    public Task<IReadOnlyList<EjStoredBatch>> ListAsync(string terminalId, EjSource source, long fromSequence, long toSequence, int take, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<EjStoredBatch>>([.. _batches.Where(b => b.TerminalId == terminalId && b.Source.Key == source.Key && b.Sequence >= fromSequence && b.Sequence <= toSequence).OrderBy(b => b.Sequence).Take(take)]);
        }
    }

    public Task<long> LastSequenceAsync(string terminalId, EjSource source, CancellationToken ct)
    {
        lock (_gate) { return Task.FromResult(_last.GetValueOrDefault(terminalId + "|" + source.Key)); }
    }

    public Task<bool> TryAddAsync(EjStoredBatch b, bool gapBefore, CancellationToken ct)
    {
        lock (_gate)
        {
            var k = b.TerminalId + "|" + b.Source.Key;
            if (_last.GetValueOrDefault(k) >= b.Sequence) { return Task.FromResult(false); }
            _last[k] = b.Sequence;
            _batches.Add(b);
            return Task.FromResult(true);
        }
    }
}

public sealed record EjStoredBatch(string TerminalId, EjSource Source, long Epoch, long Sequence, long StartOffset, long EndOffset, string Sha256, bool Masked, string BlobId, string KeyId, DateTimeOffset ReceivedUtc);

/// <summary>
/// Server side of EJ streaming. Per terminal and source it remembers the highest sequence stored: a batch at or below it is a duplicate and is acknowledged without
/// being stored again; a jump is stored and flagged as a gap (the agent dropped batches while offline). Every batch is checked against its SHA-256 before it is
/// encrypted and stored. Content goes only to the encrypted blob store; this class logs sizes and ids, never EJ text. SQL (ej.File, ej.Checkpoint) wraps this later.
/// </summary>
public sealed class EjIngest(EncryptedBlobStore blobs, TimeProvider time, IEjBatchIndex? index = null)
{
    private readonly SemaphoreSlim _async = new(1, 1);

    /// <summary>
    /// Same rules as <see cref="Accept"/>, but the sequence state lives in the batch index (SQL) so it survives a restart and is shared by nodes. The unique key on
    /// the index is the final duplicate guard: if two nodes race, the loser is told Duplicate. Without an index it falls back to the in-memory state.
    /// </summary>
    public async Task<EjAck> AcceptAsync(string terminalId, EjBatch b, CancellationToken ct)
    {
        if (index is null) { return Accept(terminalId, b); }
        if (Hashing.Sha256(b.Data) != b.Sha256) { return new EjAck(EjAckOutcome.Corrupt, 0); }
        await _async.WaitAsync(ct);
        try
        {
            var last = await index.LastSequenceAsync(terminalId, b.Source, ct);
            if (b.Sequence <= last) { return new EjAck(EjAckOutcome.Duplicate, last); }
            var gap = last > 0 && b.Sequence != last + 1;
            var blobId = $"{terminalId}/{b.Source.Key}/{b.Epoch}/{b.Sequence}";
            blobs.Write(blobId, b.Data, out var keyId);
            var stored = new EjStoredBatch(terminalId, b.Source, b.Epoch, b.Sequence, b.StartOffset, b.EndOffset, b.Sha256, b.Masked, blobId, keyId, time.GetUtcNow());
            if (!await index.TryAddAsync(stored, gap, ct)) { return new EjAck(EjAckOutcome.Duplicate, await index.LastSequenceAsync(terminalId, b.Source, ct)); }
            return new EjAck(EjAckOutcome.Accepted, b.Sequence, SlowDown, gap);
        }
        finally { _async.Release(); }
    }

    /// <summary>Backpressure: when set, every acknowledgement asks the sender to wait this long. The host raises it when storage or the database falls behind.</summary>
    public TimeSpan SlowDown { get; set; }

    private readonly Dictionary<string, long> _last = [];
    private readonly List<EjStoredBatch> _stored = [];
    private readonly List<(string Terminal, EjSource Source, long From, long To)> _gaps = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<EjStoredBatch> Stored
    {
        get
        {
            lock (_gate)
            {
                return [.. _stored];
            }
        }
    }

    public IReadOnlyList<(string Terminal, EjSource Source, long From, long To)> Gaps
    {
        get
        {
            lock (_gate)
            {
                return [.. _gaps];
            }
        }
    }

    /// <summary>The terminal id must come from the agent's client certificate, never from the batch.</summary>
    public EjAck Accept(string terminalId, EjBatch b)
    {
        if (Hashing.Sha256(b.Data) != b.Sha256)
        {
            return new EjAck(EjAckOutcome.Corrupt, 0);
        }

        lock (_gate)
        {
            var key = terminalId + "|" + b.Source.Key;
            var last = _last.GetValueOrDefault(key);
            if (b.Sequence <= last)
            {
                return new EjAck(EjAckOutcome.Duplicate, last);
            }

            var gap = last > 0 && b.Sequence != last + 1;
            if (gap)
            {
                _gaps.Add((terminalId, b.Source, last + 1, b.Sequence - 1));
            }

            var blobId = $"{terminalId}/{b.Source.Key}/{b.Epoch}/{b.Sequence}";
            blobs.Write(blobId, b.Data, out var keyId);
            _stored.Add(new EjStoredBatch(terminalId, b.Source, b.Epoch, b.Sequence, b.StartOffset, b.EndOffset, b.Sha256, b.Masked, blobId, keyId, time.GetUtcNow()));
            _last[key] = b.Sequence;
            return new EjAck(EjAckOutcome.Accepted, b.Sequence, SlowDown, gap);
        }
    }
}
