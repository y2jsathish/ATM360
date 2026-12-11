namespace Atm360.Inventory;

public interface IInventoryStore
{
    Task<IReadOnlyList<HardwareComponentRecord>> HardwareAsync(Guid assetId, CancellationToken ct);

    Task<IReadOnlyList<SoftwareRecord>> SoftwareAsync(Guid assetId, CancellationToken ct);

    /// <summary>Writes the new state and appends the changes as one unit.</summary>
    Task SaveAsync(Guid assetId, InventoryDiff diff, CancellationToken ct);

    Task<IReadOnlyList<InventoryChange>> ChangesAsync(Guid assetId, int take, CancellationToken ct);

    /// <summary>Current software of one kind and name across the assets given (the caller has already applied scope).</summary>
    Task<IReadOnlyList<SoftwareRecord>> SoftwareForAssetsAsync(IReadOnlyCollection<Guid> assetIds, SoftwareKind kind, string name, CancellationToken ct);

    Task<IReadOnlyList<HardwareComponentRecord>> HardwareForAssetsAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken ct);
}

/// <summary>Where reports come from. The SQL source reads the views over core.ATMDevice and core.HostTelemetry; tests supply a list.</summary>
public interface IInventorySource
{
    /// <summary>Reports for linked, live assets after the given asset sequence, in order, at most <paramref name="take"/>. Returns the last sequence read (0 when none).</summary>
    Task<(IReadOnlyList<InventoryReport> Reports, long LastSeq)> NextBatchAsync(long afterSeq, int take, CancellationToken ct);
}

public sealed class InMemoryInventoryStore : IInventoryStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, InventoryDiff> _state = [];
    private readonly List<InventoryChange> _log = [];

    public Task<IReadOnlyList<HardwareComponentRecord>> HardwareAsync(Guid assetId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<HardwareComponentRecord> r = _state.TryGetValue(assetId, out var d) ? d.Hardware : [];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<SoftwareRecord>> SoftwareAsync(Guid assetId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<SoftwareRecord> r = _state.TryGetValue(assetId, out var d) ? d.Software : [];
            return Task.FromResult(r);
        }
    }

    public Task SaveAsync(Guid assetId, InventoryDiff diff, CancellationToken ct)
    {
        lock (_gate)
        {
            _state[assetId] = diff;
            _log.AddRange(diff.Changes);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<InventoryChange>> ChangesAsync(Guid assetId, int take, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<InventoryChange> r = [.. _log.Where(c => c.AssetId == assetId).OrderByDescending(c => c.AtUtc).Take(take)];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<SoftwareRecord>> SoftwareForAssetsAsync(IReadOnlyCollection<Guid> assetIds, SoftwareKind kind, string name, CancellationToken ct)
    {
        lock (_gate)
        {
            var ids = assetIds.ToHashSet();
            IReadOnlyList<SoftwareRecord> r = [.. _state.Where(kv => ids.Contains(kv.Key)).SelectMany(kv => kv.Value.Software).Where(s => s.Kind == kind && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<HardwareComponentRecord>> HardwareForAssetsAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken ct)
    {
        lock (_gate)
        {
            var ids = assetIds.ToHashSet();
            IReadOnlyList<HardwareComponentRecord> r = [.. _state.Where(kv => ids.Contains(kv.Key)).SelectMany(kv => kv.Value.Hardware)];
            return Task.FromResult(r);
        }
    }
}
