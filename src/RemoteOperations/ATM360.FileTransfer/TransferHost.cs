using System.Collections.Concurrent;

namespace Atm360.FileTransfer;

/// <summary>
/// Server side of an upload: one <see cref="ChunkWriter"/> per transfer into a storage directory the server owns. The destination is chosen by the
/// server from the transfer id, never from anything the agent sends, so an agent cannot pick where its bytes land. The HTTP endpoints and the SQL
/// bookkeeping (ops.FileTransfer) wrap this class in a later change; it is also the test double for the agent.
/// </summary>
public sealed class TransferHost(string storageRoot, long maxBytes) : IUploadChannel, IDisposable
{
    private readonly ConcurrentDictionary<Guid, (ChunkWriter Writer, string Sha)> _active = new();

    public string PathFor(Guid transferId) => Path.Combine(storageRoot, transferId.ToString("N"));

    public Task<long> BeginAsync(Guid transferId, long size, int chunkSize, string sha256, CancellationToken ct)
    {
        if (size > maxBytes)
        {
            throw new InvalidOperationException("The file is over the server's size limit.");
        }

        var entry = _active.GetOrAdd(transferId, id => (new ChunkWriter(PathFor(id), size, chunkSize), sha256.ToLowerInvariant()));
        return Task.FromResult(entry.Writer.ConfirmedOffset);
    }

    public Task<ChunkAck> SendChunkAsync(Guid transferId, long offset, ReadOnlyMemory<byte> data, string chunkSha256, CancellationToken ct) =>
        _active.TryGetValue(transferId, out var e) ? e.Writer.WriteAsync(offset, data, chunkSha256, ct) : throw new InvalidOperationException("Unknown transfer.");

    public async Task<CompleteResult> CompleteAsync(Guid transferId, CancellationToken ct)
    {
        if (!_active.TryGetValue(transferId, out var e))
        {
            throw new InvalidOperationException("Unknown transfer.");
        }

        var r = await e.Writer.CompleteAsync(e.Sha, false, ct);
        if (r.Ok)
        {
            _active.TryRemove(transferId, out _);
        }

        return r;
    }

    public void Cancel(Guid transferId)
    {
        if (_active.TryRemove(transferId, out var e))
        {
            e.Writer.Abort();
        }
    }

    /// <summary>Closes every open partial file. Partial files stay on disk so a transfer can resume after the host restarts.</summary>
    public void Dispose()
    {
        foreach (var e in _active.Values)
        {
            e.Writer.Dispose();
        }

        _active.Clear();
    }
}
