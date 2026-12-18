using Atm360.FileTransfer;
using Atm360.RemoteOperations;

namespace Atm360.Ej;

public enum EjAckOutcome
{
    Accepted,

    /// <summary>The server already has this sequence. Treated as delivered.</summary>
    Duplicate,

    /// <summary>The batch was damaged in transit. Sent again.</summary>
    Corrupt,
}

/// <summary>The server's answer. <see cref="SlowDown"/> is backpressure: the sender waits that long before the next batch.</summary>
public sealed record EjAck(EjAckOutcome Outcome, long ConfirmedSequence, TimeSpan SlowDown = default, bool GapBefore = false);

public interface IEjChannel
{
    Task<EjAck> SendAsync(EjBatch batch, CancellationToken ct);
}

public sealed class EjOptions
{
    public int MaxAttempts { get; init; } = 5;

    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan RetryMax { get; init; } = TimeSpan.FromMinutes(2);

    public long BytesPerSecond { get; init; }

    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (d, ct) => Task.Delay(d, ct);

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

public sealed record CollectResult(int Batches, int Rotations, int FilesSeen);

/// <summary>
/// One collection pass on the agent: discover files, read each one's next complete records, write them to the spool, then move the checkpoint. The spool is durable,
/// so moving the checkpoint at that point loses nothing if the network is down. Sending is separate (<see cref="EjUploader"/>). This class has no way to delete
/// or modify a source file; retention of the source is not a collector decision.
/// </summary>
public sealed class EjCollector(EjProfile profile, ICheckpointStore checkpoints, FileBatchSpool spool, TimeProvider time)
{
    private readonly EjDiscovery _discovery = new(profile);

    public CollectResult CollectOnce()
    {
        var now = time.GetUtcNow();
        var batches = 0;
        var rotations = 0;
        var files = _discovery.Discover();
        foreach (var f in files)
        {
            var path = _discovery.PathOf(f.Source);
            if (path is null)
            {
                continue;
            }

            var cp = checkpoints.Get(f.Source) ?? EjCheckpoint.Start(f.Source);
            // Keep reading while there is more to take, so a large backlog is drained in bounded batches.
            for (var guard = 0; guard < 1000; guard++)
            {
                EjRead r;
                try
                {
                    r = EjTailer.ReadNext(path, profile, cp, flushTail: _discovery.IsQuiet(f, now));
                }
                catch (IOException)
                {
                    break;   // the file is busy or gone; try again next pass
                }

                if (r.Rotated)
                {
                    rotations++;
                }

                if (r.Batch is null)
                {
                    checkpoints.Save(r.Next);
                    break;
                }

                spool.Enqueue(r.Batch);
                checkpoints.Save(r.Next);
                cp = r.Next;
                batches++;
            }
        }

        return new CollectResult(batches, rotations, files.Count);
    }
}

public sealed record UploadResult(int Sent, int Duplicates, int Remaining, string? Error);

/// <summary>Sends spooled batches in order. A batch leaves the spool only after the server confirms it; a failure keeps it for the next pass.</summary>
public sealed class EjUploader(FileBatchSpool spool, IEjChannel channel, EjOptions options)
{
    public async Task<UploadResult> PumpAsync(CancellationToken ct)
    {
        var throttle = new Throttle(options.BytesPerSecond);
        var sent = 0;
        var dups = 0;
        var pending = spool.Pending();
        foreach (var b in pending)
        {
            var wait = throttle.Reserve(b.Data.Length, options.Time.GetUtcNow());
            if (wait > TimeSpan.Zero)
            {
                await options.Delay(wait, ct);
            }

            EjAck? ack = null;
            for (var attempt = 1; attempt <= options.MaxAttempts && ack is null; attempt++)
            {
                try
                {
                    var a = await channel.SendAsync(b, ct);
                    if (a.Outcome == EjAckOutcome.Corrupt)
                    {
                        throw new TransientTransferException("The server saw a damaged batch.");
                    }

                    ack = a;
                }
                catch (Exception ex) when (ex is TransientTransferException or HttpRequestException or IOException)
                {
                    if (attempt == options.MaxAttempts)
                    {
                        return new UploadResult(sent, dups, spool.Pending().Count, $"Stopped after {attempt} attempts: {ex.Message}");
                    }

                    await options.Delay(RetryPolicy.Delay(attempt, options.RetryBase, options.RetryMax), ct);
                }
            }

            spool.Remove(b.Source, b.Sequence);
            if (ack!.Outcome == EjAckOutcome.Duplicate)
            {
                dups++;
            }
            else
            {
                sent++;
            }

            if (ack.SlowDown > TimeSpan.Zero)
            {
                await options.Delay(ack.SlowDown, ct);
            }
        }

        return new UploadResult(sent, dups, 0, null);
    }
}
