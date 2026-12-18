using System.Security.Cryptography;

namespace Atm360.FileTransfer;

public enum ChunkOutcome
{
    Accepted,

    /// <summary>The same bytes were already stored at that offset. Safe to ignore; the sender should continue from <see cref="ChunkAck.ConfirmedOffset"/>.</summary>
    Duplicate,

    /// <summary>The offset is not the next expected one. The sender must resume from <see cref="ChunkAck.ConfirmedOffset"/>.</summary>
    WrongOffset,

    HashMismatch,
    TooLarge,
}

public sealed record ChunkAck(ChunkOutcome Outcome, long ConfirmedOffset);

public sealed record CompleteResult(bool Ok, string? Error, string? Sha256, string? BackupPath = null);

public static class Hex
{
    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static async Task<string> Sha256FileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }
}

/// <summary>
/// Receives a file in fixed-size chunks into <c>name.part</c> beside the final path, then verifies the whole-file SHA-256 and renames it into place.
/// Resume is by file length: on open, a partly written chunk is cut off, so the confirmed offset is always a whole number of chunks.
/// Each chunk carries its own SHA-256. A repeated chunk with identical bytes is accepted as a duplicate, so a lost acknowledgement does no harm.
/// Overwriting an existing file keeps the old one as <c>name.bak</c>. Nothing here executes the file.
/// </summary>
public sealed class ChunkWriter : IDisposable
{
    private readonly string _final;
    private readonly string _part;
    private readonly FileStream _fs;

    public ChunkWriter(string finalPath, long size, int chunkSize)
    {
        if (size < 0 || chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        _final = finalPath;
        _part = finalPath + ".part";
        Size = size;
        ChunkSize = chunkSize;
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        _fs = new FileStream(_part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.WriteThrough);
        var whole = _fs.Length == size ? size : _fs.Length / chunkSize * chunkSize;
        if (whole > size)
        {
            whole = 0;   // a leftover from a different transfer
        }

        _fs.SetLength(whole);
        _fs.Position = whole;
    }

    public long Size { get; }

    public int ChunkSize { get; }

    public long ConfirmedOffset => _fs.Length;

    public async Task<ChunkAck> WriteAsync(long offset, ReadOnlyMemory<byte> data, string chunkSha256, CancellationToken ct)
    {
        if (!string.Equals(Hex.Sha256(data.Span), chunkSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new ChunkAck(ChunkOutcome.HashMismatch, ConfirmedOffset);
        }

        if (offset < ConfirmedOffset)
        {
            // Already have this range: accept as a duplicate only if the bytes are the same.
            if (offset + data.Length <= ConfirmedOffset && offset % ChunkSize == 0 && await SameAsStoredAsync(offset, data, ct))
            {
                return new ChunkAck(ChunkOutcome.Duplicate, ConfirmedOffset);
            }

            return new ChunkAck(ChunkOutcome.WrongOffset, ConfirmedOffset);
        }

        if (offset != ConfirmedOffset)
        {
            return new ChunkAck(ChunkOutcome.WrongOffset, ConfirmedOffset);
        }

        var isLast = offset + data.Length == Size;
        if (offset + data.Length > Size || data.Length > ChunkSize || (data.Length < ChunkSize && !isLast) || data.Length == 0)
        {
            return new ChunkAck(ChunkOutcome.TooLarge, ConfirmedOffset);
        }

        _fs.Position = offset;
        await _fs.WriteAsync(data, ct);
        await _fs.FlushAsync(ct);
        return new ChunkAck(ChunkOutcome.Accepted, ConfirmedOffset);
    }

    private async Task<bool> SameAsStoredAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var stored = new byte[data.Length];
        _fs.Position = offset;
        await _fs.ReadExactlyAsync(stored, ct);
        _fs.Position = _fs.Length;
        return stored.AsSpan().SequenceEqual(data.Span);
    }

    /// <summary>Checks length and SHA-256, then moves into place. A failed check leaves the .part file so the sender can resume or the operator can cancel.</summary>
    public async Task<CompleteResult> CompleteAsync(string expectedSha256, bool allowOverwrite, CancellationToken ct)
    {
        if (ConfirmedOffset != Size)
        {
            return new CompleteResult(false, $"The file is incomplete: {ConfirmedOffset} of {Size} bytes.", null);
        }

        await _fs.FlushAsync(ct);
        _fs.Position = 0;
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(_fs, ct)).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new CompleteResult(false, "The SHA-256 of the received file does not match.", actual);
        }

        string? backup = null;
        if (File.Exists(_final) && !allowOverwrite)
        {
            return new CompleteResult(false, "The file exists and overwriting is not approved.", actual);   // stream stays open so the caller can abort or retry
        }

        _fs.Dispose();
        if (File.Exists(_final))
        {
            backup = _final + ".bak";
            File.Move(_final, backup, overwrite: true);
        }

        File.Move(_part, _final);   // same directory, so this is an atomic rename
        return new CompleteResult(true, null, actual, backup);
    }

    /// <summary>Removes the partial file. The source file on the other side is never touched.</summary>
    public void Abort()
    {
        _fs.Dispose();
        if (File.Exists(_part))
        {
            File.Delete(_part);
        }
    }

    public void Dispose() => _fs.Dispose();
}
