namespace Atm360.AssetManagement;

public enum StoreOutcome
{
    Ok,
    NotFound,
    VersionConflict,
    DuplicateSerial,
    DuplicateTag,
    DuplicateTerminalLink,

    /// <summary>The bank, region or site code is not defined.</summary>
    UnknownLocation,
}

/// <summary>
/// Persistence for assets. The SQL Server implementation arrives with the REST endpoints; it must keep the same rules the in-memory store keeps:
/// uniqueness is checked and the write made in one step, the version is checked on every replace, and the two history lists are append only.
/// </summary>
public interface IAssetStore
{
    Task<Asset?> GetAsync(Guid id, CancellationToken ct);

    Task<Asset?> FindByTerminalAsync(string terminalId, CancellationToken ct);

    /// <summary>Adds the asset and its first history row as one unit.</summary>
    Task<StoreOutcome> AddAsync(Asset asset, AssetStateChange firstState, CancellationToken ct);

    /// <summary>
    /// Replaces the asset only if the stored version equals <paramref name="expectedVersion"/>, and appends the history rows in the same unit, so the record and its
    /// history cannot disagree. The caller sets the new version (the old one plus one).
    /// </summary>
    Task<StoreOutcome> ReplaceAsync(Asset asset, long expectedVersion, AssetStateChange? state, IReadOnlyList<AssetFieldChange> fields, CancellationToken ct);

    Task<IReadOnlyList<Asset>> QueryAsync(AssetQuery query, FleetScope scope, int limit, CancellationToken ct);

    Task<IReadOnlyList<AssetStateChange>> StateHistoryAsync(Guid assetId, CancellationToken ct);

    Task<IReadOnlyList<AssetFieldChange>> FieldHistoryAsync(Guid assetId, CancellationToken ct);
}

/// <summary>Thread-safe store for tests and development.</summary>
public sealed class InMemoryAssetStore : IAssetStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Asset> _assets = [];
    private readonly List<AssetStateChange> _states = [];
    private readonly List<AssetFieldChange> _fields = [];
    private long _seq;

    public Task<Asset?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_assets.GetValueOrDefault(id));
        }
    }

    public Task<Asset?> FindByTerminalAsync(string terminalId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_assets.Values.FirstOrDefault(a => !AssetLifecycle.IsEnded(a.State) && string.Equals(a.TerminalId, terminalId, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<StoreOutcome> AddAsync(Asset asset, AssetStateChange firstState, CancellationToken ct)
    {
        lock (_gate)
        {
            var clash = Clash(asset);
            if (clash != StoreOutcome.Ok)
            {
                return Task.FromResult(clash);
            }

            _assets[asset.Id] = asset with { Seq = ++_seq };
            _states.Add(firstState);
            return Task.FromResult(StoreOutcome.Ok);
        }
    }

    public Task<StoreOutcome> ReplaceAsync(Asset asset, long expectedVersion, AssetStateChange? state, IReadOnlyList<AssetFieldChange> fields, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_assets.TryGetValue(asset.Id, out var current))
            {
                return Task.FromResult(StoreOutcome.NotFound);
            }

            if (current.Version != expectedVersion)
            {
                return Task.FromResult(StoreOutcome.VersionConflict);
            }

            var clash = Clash(asset);
            if (clash != StoreOutcome.Ok)
            {
                return Task.FromResult(clash);
            }

            _assets[asset.Id] = asset with { Seq = current.Seq };
            if (state is not null)
            {
                _states.Add(state);
            }

            _fields.AddRange(fields);
            return Task.FromResult(StoreOutcome.Ok);
        }
    }

    // Caller holds the lock. Ended (disposed or cancelled) assets do not hold their serial, tag or terminal link.
    private StoreOutcome Clash(Asset a)
    {
        if (AssetLifecycle.IsEnded(a.State))
        {
            return StoreOutcome.Ok;
        }

        foreach (var o in _assets.Values)
        {
            if (o.Id == a.Id || AssetLifecycle.IsEnded(o.State))
            {
                continue;
            }

            if (o.Vendor == a.Vendor && string.Equals(o.SerialNumber, a.SerialNumber, StringComparison.OrdinalIgnoreCase))
            {
                return StoreOutcome.DuplicateSerial;
            }

            if (string.Equals(o.BankCode, a.BankCode, StringComparison.OrdinalIgnoreCase) && string.Equals(o.AssetTag, a.AssetTag, StringComparison.OrdinalIgnoreCase))
            {
                return StoreOutcome.DuplicateTag;
            }

            if ((a.AtmId is not null && o.AtmId == a.AtmId) || (a.TerminalId is not null && string.Equals(o.TerminalId, a.TerminalId, StringComparison.OrdinalIgnoreCase)))
            {
                return StoreOutcome.DuplicateTerminalLink;
            }
        }

        return StoreOutcome.Ok;
    }

    public Task<IReadOnlyList<Asset>> QueryAsync(AssetQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IEnumerable<Asset> rows = _assets.Values.Where(a => a.Seq > q.AfterSeq && scope.Allows(a));
            if (q.BankCode is not null)
            {
                rows = rows.Where(a => string.Equals(a.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.RegionCode is not null)
            {
                rows = rows.Where(a => string.Equals(a.RegionCode, q.RegionCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.Vendor is { } v)
            {
                rows = rows.Where(a => a.Vendor == v);
            }

            if (q.State is { } s)
            {
                rows = rows.Where(a => a.State == s);
            }

            if (!string.IsNullOrWhiteSpace(q.Text))
            {
                var t = q.Text.Trim();
                rows = rows.Where(a => a.AssetTag.Contains(t, StringComparison.OrdinalIgnoreCase) || a.SerialNumber.Contains(t, StringComparison.OrdinalIgnoreCase)
                    || a.Model.Contains(t, StringComparison.OrdinalIgnoreCase) || (a.TerminalId?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            IReadOnlyList<Asset> result = [.. rows.OrderBy(a => a.Seq).Take(limit)];
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<AssetStateChange>> StateHistoryAsync(Guid assetId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<AssetStateChange> r = [.. _states.Where(s => s.AssetId == assetId)];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<AssetFieldChange>> FieldHistoryAsync(Guid assetId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<AssetFieldChange> r = [.. _fields.Where(s => s.AssetId == assetId)];
            return Task.FromResult(r);
        }
    }
}
