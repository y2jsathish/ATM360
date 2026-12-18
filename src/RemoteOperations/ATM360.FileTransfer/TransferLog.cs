namespace Atm360.FileTransfer;

public enum TransferState : byte
{
    Pending = 1,
    Running = 2,
    Verifying = 3,
    Completed = 4,
    Failed = 5,
    Canceled = 6,
}

/// <summary>History row for one transfer (ops.FileTransfer). Names a root and a relative name, never a server path.</summary>
public sealed record TransferRecord(
    Guid TransferId, Guid CommandId, int AtmId, string TerminalId, TransferDirection Direction, string RootId, string RelativeName, long SizeBytes, int ChunkSize,
    long ConfirmedOffset, string? Sha256, TransferState State, int Attempts, DateTimeOffset StartedUtc, DateTimeOffset UpdatedUtc, DateTimeOffset? CompletedUtc, string? Error);

/// <summary>Where transfer history is kept. The server uses SQL; <see cref="InMemoryTransferLog"/> serves tests and hosts without a database.</summary>
public interface ITransferLog
{
    /// <summary>Records a begin. A repeated begin for the same transfer (a resume) counts an attempt and keeps the original start time.</summary>
    Task BeginAsync(TransferRecord record, CancellationToken ct);

    Task ProgressAsync(Guid transferId, long confirmedOffset, DateTimeOffset now, CancellationToken ct);

    Task FinishAsync(Guid transferId, TransferState state, string? sha256, string? error, DateTimeOffset now, CancellationToken ct);

    Task<IReadOnlyList<TransferRecord>> ListAsync(string? terminalId, int take, CancellationToken ct);

    Task<TransferRecord?> GetAsync(Guid transferId, CancellationToken ct);

    /// <summary>Marks transfers still Running or Pending that have not moved since <paramref name="idleSince"/> as Failed ("abandoned"). Returns how many. Completed and canceled rows are never touched.</summary>
    Task<int> SweepAbandonedAsync(DateTimeOffset idleSince, DateTimeOffset now, CancellationToken ct);
}

public sealed class InMemoryTransferLog : ITransferLog
{
    private readonly Dictionary<Guid, TransferRecord> _rows = [];
    private readonly Lock _gate = new();

    public Task BeginAsync(TransferRecord r, CancellationToken ct)
    {
        lock (_gate)
        {
            _rows[r.TransferId] = _rows.TryGetValue(r.TransferId, out var old)
                ? old.State is TransferState.Completed or TransferState.Canceled
                    ? old
                    : old with { Attempts = old.Attempts + 1, State = TransferState.Running, UpdatedUtc = r.UpdatedUtc, Error = null, ConfirmedOffset = Math.Max(old.ConfirmedOffset, r.ConfirmedOffset) }
                : r with { Attempts = 1, State = TransferState.Running };
        }

        return Task.CompletedTask;
    }

    public Task ProgressAsync(Guid transferId, long confirmedOffset, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(transferId, out var r) && r.State == TransferState.Running && confirmedOffset >= r.ConfirmedOffset)
            {
                _rows[transferId] = r with { ConfirmedOffset = confirmedOffset, UpdatedUtc = now };
            }
        }

        return Task.CompletedTask;
    }

    public Task FinishAsync(Guid transferId, TransferState state, string? sha256, string? error, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(transferId, out var r) && r.State is not (TransferState.Completed or TransferState.Canceled))
            {
                _rows[transferId] = r with { State = state, Sha256 = sha256 ?? r.Sha256, Error = error is { Length: > 500 } ? error[..500] : error, UpdatedUtc = now, CompletedUtc = now, ConfirmedOffset = state == TransferState.Completed ? r.SizeBytes : r.ConfirmedOffset };
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> SweepAbandonedAsync(DateTimeOffset idleSince, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var n = 0;
            foreach (var r in _rows.Values.Where(r => r.State is TransferState.Running or TransferState.Pending && r.UpdatedUtc < idleSince).ToList())
            {
                _rows[r.TransferId] = r with { State = TransferState.Failed, Error = "Abandoned: no progress.", UpdatedUtc = now, CompletedUtc = now };
                n++;
            }

            return Task.FromResult(n);
        }
    }

    public Task<TransferRecord?> GetAsync(Guid transferId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_rows.GetValueOrDefault(transferId));
        }
    }

    public Task<IReadOnlyList<TransferRecord>> ListAsync(string? terminalId, int take, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<TransferRecord>>([.. _rows.Values.Where(r => terminalId is null || r.TerminalId == terminalId).OrderByDescending(r => r.StartedUtc).Take(Math.Clamp(take, 1, 500))]);
        }
    }
}
