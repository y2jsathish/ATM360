using Atm360.RemoteOperations;

namespace Atm360.FileTransfer;

public sealed class TransientTransferException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record TransferProgress(long BytesDone, long TotalBytes, int Attempt, string Stage);

public sealed record TransferOutcome(bool Ok, string? Error, long BytesSent, int Retries, bool Canceled = false);

/// <summary>What the agent needs from the server for an upload. The HTTPS client (mutual TLS) implements it; tests use <see cref="TransferHost"/>.</summary>
public interface IUploadChannel
{
    Task<long> BeginAsync(Guid transferId, long size, int chunkSize, string sha256, CancellationToken ct);

    Task<ChunkAck> SendChunkAsync(Guid transferId, long offset, ReadOnlyMemory<byte> data, string chunkSha256, CancellationToken ct);

    Task<CompleteResult> CompleteAsync(Guid transferId, CancellationToken ct);
}

/// <summary>What the agent needs from the server for a download.</summary>
public interface IDownloadChannel
{
    Task<ReadOnlyMemory<byte>> GetChunkAsync(Guid transferId, long offset, int length, CancellationToken ct);
}

public sealed class TransferOptions
{
    public int ChunkSize { get; init; } = 1024 * 1024;

    public int MaxAttempts { get; init; } = 6;

    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan RetryMax { get; init; } = TimeSpan.FromMinutes(2);

    public long BytesPerSecond { get; init; }

    /// <summary>Waits between attempts and for the throttle. Replaced in tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (d, ct) => Task.Delay(d, ct);

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// The agent side of a transfer. Re-checks the policy itself, reads or writes only inside the approved root, resumes after a failure from the server's
/// confirmed offset, backs off between attempts, honours cancellation, and never deletes or changes the source file.
/// </summary>
public sealed class TransferRunner(TransferPolicy policy, TransferOptions options)
{
    public async Task<TransferOutcome> UploadAsync(Guid transferId, string rootId, string relativeName, IUploadChannel channel, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var info = TryInfo(policy, rootId, relativeName, out var full, out var denied);
        if (info is null)
        {
            return new TransferOutcome(false, denied, 0, 0);
        }

        var size = info.Length;
        var d = policy.Authorize(rootId, relativeName, TransferDirection.AtmToServer, size);
        if (!d.Allowed)
        {
            return new TransferOutcome(false, d.Reason, 0, 0);
        }

        string sha;
        try
        {
            sha = await Hex.Sha256FileAsync(full!, ct);
        }
        catch (OperationCanceledException)
        {
            return new TransferOutcome(false, "Canceled.", 0, 0, true);
        }
        catch (IOException ex)
        {
            return new TransferOutcome(false, "The file could not be read: " + ex.Message, 0, 0);
        }

        var throttle = new Throttle(options.BytesPerSecond);
        var retries = 0;
        long sent = 0;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var offset = await channel.BeginAsync(transferId, size, options.ChunkSize, sha, ct);
                await using var fs = new FileStream(full!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
                if (fs.Length != size)
                {
                    return new TransferOutcome(false, "The file changed while it was being sent.", sent, retries);
                }

                var buf = new byte[options.ChunkSize];
                while (offset < size)
                {
                    ct.ThrowIfCancellationRequested();
                    var want = (int)Math.Min(options.ChunkSize, size - offset);
                    fs.Position = offset;
                    await fs.ReadExactlyAsync(buf.AsMemory(0, want), ct);
                    var wait = throttle.Reserve(want, options.Time.GetUtcNow());
                    if (wait > TimeSpan.Zero)
                    {
                        await options.Delay(wait, ct);
                    }

                    var ack = await channel.SendChunkAsync(transferId, offset, buf.AsMemory(0, want), Hex.Sha256(buf.AsSpan(0, want)), ct);
                    if (ack.Outcome is ChunkOutcome.HashMismatch)
                    {
                        throw new TransientTransferException("The server saw a damaged chunk.");
                    }

                    if (ack.Outcome is ChunkOutcome.TooLarge)
                    {
                        return new TransferOutcome(false, "The server refused the chunk as too large.", sent, retries);
                    }

                    if (ack.Outcome is ChunkOutcome.Accepted)
                    {
                        sent += want;
                    }

                    offset = ack.ConfirmedOffset;   // resume point, whatever the server says it holds
                    progress?.Report(new TransferProgress(offset, size, attempt, "sending"));
                }

                var done = await channel.CompleteAsync(transferId, ct);
                return done.Ok ? new TransferOutcome(true, null, sent, retries) : new TransferOutcome(false, done.Error, sent, retries);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new TransferOutcome(false, "Canceled.", sent, retries, true);
            }
            catch (InvalidOperationException ex)
            {
                return new TransferOutcome(false, "The server refused the transfer: " + ex.Message, sent, retries);   // a refusal is final; retrying cannot change it
            }
            catch (Exception ex) when (ex is TransientTransferException or IOException or HttpRequestException)
            {
                if (attempt >= options.MaxAttempts)
                {
                    return new TransferOutcome(false, $"Gave up after {attempt} attempts: {ex.Message}", sent, retries);
                }

                retries++;
                try
                {
                    await options.Delay(RetryPolicy.Delay(attempt, options.RetryBase, options.RetryMax), ct);
                }
                catch (OperationCanceledException)
                {
                    return new TransferOutcome(false, "Canceled.", sent, retries, true);
                }
            }
        }
    }

    public async Task<TransferOutcome> DownloadAsync(Guid transferId, string rootId, string relativeName, long size, string sha256, bool overwriteApproved, bool executableApproved,
        IDownloadChannel channel, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var d = policy.Authorize(rootId, relativeName, TransferDirection.ServerToAtm, size, overwriteApproved, executableApproved);
        if (!d.Allowed)
        {
            return new TransferOutcome(false, d.Reason, 0, 0);
        }

        var root = policy.Find(rootId)!;
        var throttle = new Throttle(options.BytesPerSecond);
        var retries = 0;
        long received = 0;
        for (var attempt = 1; ; attempt++)
        {
            ChunkWriter? writer = null;
            try
            {
                writer = new ChunkWriter(d.FullPath!, size, options.ChunkSize);
                while (writer.ConfirmedOffset < size)
                {
                    ct.ThrowIfCancellationRequested();
                    var offset = writer.ConfirmedOffset;
                    var want = (int)Math.Min(options.ChunkSize, size - offset);
                    var wait = throttle.Reserve(want, options.Time.GetUtcNow());
                    if (wait > TimeSpan.Zero)
                    {
                        await options.Delay(wait, ct);
                    }

                    var data = await channel.GetChunkAsync(transferId, offset, want, ct);
                    var ack = await writer.WriteAsync(offset, data, Hex.Sha256(data.Span), ct);
                    if (ack.Outcome is not ChunkOutcome.Accepted and not ChunkOutcome.Duplicate)
                    {
                        throw new TransientTransferException("The chunk was refused: " + ack.Outcome);
                    }

                    received += want;
                    progress?.Report(new TransferProgress(writer.ConfirmedOffset, size, attempt, "receiving"));
                }

                var done = await writer.CompleteAsync(sha256, root.AllowOverwrite && overwriteApproved, ct);
                if (!done.Ok)
                {
                    writer.Abort();   // a wrong whole-file hash means the data is bad; do not keep it
                    return new TransferOutcome(false, done.Error, received, retries);
                }

                return new TransferOutcome(true, null, received, retries);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                writer?.Abort();
                return new TransferOutcome(false, "Canceled.", received, retries, true);
            }
            catch (Exception ex) when (ex is TransientTransferException or IOException or HttpRequestException)
            {
                writer?.Dispose();   // keep the .part file so the next attempt resumes
                if (attempt >= options.MaxAttempts)
                {
                    return new TransferOutcome(false, $"Gave up after {attempt} attempts: {ex.Message}", received, retries);
                }

                retries++;
                try
                {
                    await options.Delay(RetryPolicy.Delay(attempt, options.RetryBase, options.RetryMax), ct);
                }
                catch (OperationCanceledException)
                {
                    return new TransferOutcome(false, "Canceled.", received, retries, true);
                }
            }
        }
    }

    private static FileInfo? TryInfo(TransferPolicy policy, string rootId, string relativeName, out string? full, out string? denied)
    {
        full = null;
        denied = null;
        var root = policy.Find(rootId);
        if (root is null)
        {
            denied = "The root is not approved.";
            return null;
        }

        var p = PathPolicy.Resolve(root.Path, relativeName);
        if (!p.Ok)
        {
            denied = p.Reason;
            return null;
        }

        var fi = new FileInfo(p.FullPath!);
        if (!fi.Exists)
        {
            denied = "The file does not exist.";
            return null;
        }

        full = p.FullPath;
        return fi;
    }
}
