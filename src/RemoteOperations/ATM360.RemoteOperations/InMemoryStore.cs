namespace Atm360.RemoteOperations;

/// <summary>For tests and development only. Production persists to the ops tables (db/18_RemoteOperations.sql).</summary>
public sealed class InMemoryCommandStore : ICommandStore
{
    private readonly Dictionary<Guid, CommandRecord> _byId = [];
    private readonly Lock _gate = new();

    public Task<CommandRecord?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_byId.GetValueOrDefault(id));
        }
    }

    public Task<CommandRecord?> FindByIdempotencyAsync(string requestedBy, string idempotencyKey, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_byId.Values.FirstOrDefault(r => string.Equals(r.RequestedBy, requestedBy, StringComparison.OrdinalIgnoreCase) && r.IdempotencyKey == idempotencyKey));
        }
    }

    public Task<bool> TryAddAsync(CommandRecord record, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_byId.Values.Any(r => string.Equals(r.RequestedBy, record.RequestedBy, StringComparison.OrdinalIgnoreCase) && r.IdempotencyKey == record.IdempotencyKey))
            {
                return Task.FromResult(false);
            }

            _byId[record.Id] = record with { Version = 1 };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryUpdateAsync(CommandRecord updated, int expectedVersion, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(updated.Id, out var cur) || cur.Version != expectedVersion)
            {
                return Task.FromResult(false);
            }

            _byId[updated.Id] = updated with { Version = expectedVersion + 1 };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<CommandRecord>> ListOpenForTerminalAsync(string terminalId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<CommandRecord>>([.. _byId.Values.Where(r => r.TerminalId == terminalId && !CommandStateMachine.IsTerminal(r.State)).OrderBy(r => r.CreatedUtc)]);
        }
    }

    public Task<IReadOnlyList<CommandRecord>> ListOpenAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<CommandRecord>>([.. _byId.Values.Where(r => !CommandStateMachine.IsTerminal(r.State)).OrderBy(r => r.CreatedUtc)]);
        }
    }

    public Task<int> CountOpenForAtmAsync(int atmId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_byId.Values.Count(r => r.AtmId == atmId && !CommandStateMachine.IsTerminal(r.State)));
        }
    }

    public Task<IReadOnlyList<CommandRecord>> ListAsync(string? terminalId, CommandState? state, int take, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<CommandRecord>>([.. _byId.Values.Where(r => (terminalId is null || r.TerminalId == terminalId) && (state is null || r.State == state)).OrderByDescending(r => r.CreatedUtc).Take(take)]);
        }
    }
}
