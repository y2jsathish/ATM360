using Atm360.AssetManagement;
using Atm360.Compliance;
using Atm360.Provisioning;

namespace Atm360.CapacityPlanning;

/// <summary>The status the Status Projection last stored for every active terminal. The SQL version reads core.ATM and nothing else.</summary>
public interface IFleetStatusSource
{
    Task<IReadOnlyList<TerminalStatus>> StatusesAsync(CancellationToken ct);
}

public sealed class InMemoryFleetStatusSource : IFleetStatusSource
{
    public List<TerminalStatus> Items { get; } = [];

    public Task<IReadOnlyList<TerminalStatus>> StatusesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TerminalStatus>>([.. Items]);
}

public interface ICapacityStore
{
    Task SaveSnapshotAsync(HealthSnapshot s, CancellationToken ct);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<HealthSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct);

    Task<IReadOnlyList<RefreshPlan>> PlansAsync(string? bank, FleetScope scope, CancellationToken ct);

    Task<RefreshPlan?> GetPlanAsync(Guid id, CancellationToken ct);

    /// <summary>Creates when <paramref name="expectedRevision"/> is 0 (Duplicate if the bank, year and quarter exist), otherwise replaces conditionally.</summary>
    Task<CaseStoreOutcome> SavePlanAsync(RefreshPlan p, long expectedRevision, CancellationToken ct);
}

public sealed class InMemoryCapacityStore : ICapacityStore
{
    private readonly object _gate = new();
    private readonly List<HealthSnapshot> _snapshots = [];
    private readonly Dictionary<Guid, RefreshPlan> _plans = [];
    private long _seq;

    public Task SaveSnapshotAsync(HealthSnapshot s, CancellationToken ct)
    {
        lock (_gate)
        {
            _snapshots.Add(s with { Seq = ++_seq });
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HealthSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<HealthSnapshot>>([.. _snapshots
                .Where(s => (bank is null || string.Equals(s.BankCode, bank, StringComparison.OrdinalIgnoreCase)) && (scope.Banks is null || scope.Banks.Contains(s.BankCode, StringComparer.OrdinalIgnoreCase)))
                .OrderByDescending(s => s.Seq).Take(limit)]);
        }
    }

    public Task<IReadOnlyList<RefreshPlan>> PlansAsync(string? bank, FleetScope scope, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RefreshPlan>>([.. _plans.Values
                .Where(p => (bank is null || string.Equals(p.BankCode, bank, StringComparison.OrdinalIgnoreCase)) && (scope.Banks is null || scope.Banks.Contains(p.BankCode, StringComparer.OrdinalIgnoreCase)))
                .OrderBy(p => p.BankCode, StringComparer.Ordinal).ThenBy(p => p.Year).ThenBy(p => p.Quarter)]);
        }
    }

    public Task<RefreshPlan?> GetPlanAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_plans.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> SavePlanAsync(RefreshPlan p, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            var clash = _plans.Values.Any(x => x.Id != p.Id && string.Equals(x.BankCode, p.BankCode, StringComparison.OrdinalIgnoreCase) && x.Year == p.Year && x.Quarter == p.Quarter);
            if (expectedRevision == 0)
            {
                if (clash || _plans.ContainsKey(p.Id))
                {
                    return Task.FromResult(CaseStoreOutcome.Duplicate);
                }

                _plans[p.Id] = p with { Seq = ++_seq };
                return Task.FromResult(CaseStoreOutcome.Ok);
            }

            if (!_plans.TryGetValue(p.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            if (clash)
            {
                return Task.FromResult(CaseStoreOutcome.Duplicate);
            }

            _plans[p.Id] = p with { Seq = cur.Seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }
}

public static class AssetLoader
{
    /// <summary>Reads assets in scope page by page up to <paramref name="take"/>. Truncated is true when there were more.</summary>
    public static async Task<(IReadOnlyList<Asset> Items, bool Truncated)> LoadAsync(AssetService assets, FleetScope scope, string? bank, string? region, FleetVendor? vendor, int take, bool includeEnded, CancellationToken ct)
    {
        var list = new List<Asset>();
        long after = 0;
        var truncated = false;
        while (true)
        {
            var page = (await assets.ListAsync(new AssetQuery { BankCode = bank, RegionCode = region, Vendor = vendor, AfterSeq = after, PageSize = 500 }, scope, ct)).Value!;
            list.AddRange(includeEnded ? page.Items : page.Items.Where(a => !AssetLifecycle.IsEnded(a.State)));
            if (page.NextAfterSeq is not { } n)
            {
                break;
            }

            if (list.Count >= take)
            {
                truncated = true;
                break;
            }

            after = n;
        }

        return ([.. list.Take(take)], truncated || list.Count > take);
    }
}

/// <summary>Fleet health (18K): roll-ups of the stored live status, joined to the asset repository. Reads only. Saves snapshots for trends.</summary>
public sealed class FleetHealthService(AssetService assets, IFleetStatusSource status, ICapacityStore store, CapacityOptions options, TimeProvider time)
{
    public async Task<FleetHealthReport> ReportAsync(FleetScope scope, string? bank, string? region, FleetVendor? vendor, CancellationToken ct)
    {
        var (items, truncated) = await AssetLoader.LoadAsync(assets, scope, bank?.ToUpperInvariant(), region, vendor, options.MaxAssets, false, ct);
        return HealthCalculator.Build(items, await status.StatusesAsync(ct), time.GetUtcNow(), truncated);
    }

    /// <summary>One snapshot per bank in scope, from a single read.</summary>
    public async Task<IReadOnlyList<HealthSnapshot>> TakeSnapshotsAsync(string actor, FleetScope scope, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var (items, truncated) = await AssetLoader.LoadAsync(assets, scope, null, null, null, options.MaxAssets, false, ct);
        var statuses = await status.StatusesAsync(ct);
        var taken = new List<HealthSnapshot>();
        foreach (var group in items.GroupBy(a => a.BankCode.ToUpperInvariant(), StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var report = HealthCalculator.Build([.. group], statuses, now, truncated, 0);
            var snap = new HealthSnapshot(Guid.NewGuid(), 0, now, group.Key, truncated, report.Total, actor);
            await store.SaveSnapshotAsync(snap, ct);
            taken.Add(snap);
        }

        return taken;
    }

    public Task<IReadOnlyList<HealthSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct) => store.SnapshotsAsync(bank?.ToUpperInvariant(), Math.Clamp(limit, 1, 500), scope, ct);
}

/// <summary>Capacity planning (18L): growth and refresh forecasts from the asset repository and vendor model dates, and the bank's own refresh plans.</summary>
public sealed class CapacityService(AssetService assets, IVendorStore vendors, ICapacityStore store, CapacityOptions options, TimeProvider time)
{
    public async Task<GrowthForecast> GrowthAsync(FleetScope scope, string? bank, int? projectMonths, CancellationToken ct)
    {
        var (items, _) = await AssetLoader.LoadAsync(assets, scope, bank?.ToUpperInvariant(), null, null, options.MaxAssets, true, ct);
        return CapacityPlanner.Growth(items, time.GetUtcNow(), options.GrowthMonths, Math.Clamp(projectMonths ?? 12, 1, 36));
    }

    public async Task<RefreshForecast> RefreshAsync(FleetScope scope, string? bank, CancellationToken ct)
    {
        var (items, _) = await AssetLoader.LoadAsync(assets, scope, bank?.ToUpperInvariant(), null, null, options.MaxAssets, false, ct);
        return CapacityPlanner.Refresh(items, await vendors.ModelsAsync(null, ct), await store.PlansAsync(bank?.ToUpperInvariant(), scope, ct), time.GetUtcNow(), options);
    }

    public Task<IReadOnlyList<RefreshPlan>> PlansAsync(string? bank, FleetScope scope, CancellationToken ct) => store.PlansAsync(bank?.ToUpperInvariant(), scope, ct);

    /// <summary>Creates a plan when <paramref name="id"/> is null, otherwise updates that plan's units and note.</summary>
    public async Task<FleetResult<RefreshPlan>> SavePlanAsync(Guid? id, string bank, int year, int quarter, int units, string? note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<RefreshPlan>.Fail(FleetError.Disabled, "Capacity planning is not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(bank, "BankCode", 20, true) ?? AssetValidation.CheckText(note, "Note", 300, false);
        if (text is not null)
        {
            return FleetResult<RefreshPlan>.Fail(FleetError.Invalid, text);
        }

        var thisYear = time.GetUtcNow().UtcDateTime.Year;
        if (year < thisYear || year > thisYear + 10 || quarter is < 1 or > 4 || units is < 0 or > 100_000)
        {
            return FleetResult<RefreshPlan>.Fail(FleetError.Invalid, "Give a year from this year to ten years ahead, a quarter from 1 to 4 and units from 0 to 100000.");
        }

        var b = bank.Trim().ToUpperInvariant();
        if (scope.Banks is not null && !scope.Banks.Contains(b, StringComparer.OrdinalIgnoreCase))
        {
            return FleetResult<RefreshPlan>.Fail(FleetError.NotAllowed, "The bank is outside your scope.");
        }

        RefreshPlan next;
        if (id is null)
        {
            next = new RefreshPlan { Id = Guid.NewGuid(), BankCode = b, Year = year, Quarter = quarter, Units = units, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), UpdatedBy = actor.Trim(), UpdatedUtc = time.GetUtcNow() };
            expectedRevision = 0;
        }
        else
        {
            var cur = await store.GetPlanAsync(id.Value, ct);
            if (cur is null || (scope.Banks is not null && !scope.Banks.Contains(cur.BankCode, StringComparer.OrdinalIgnoreCase)))
            {
                return FleetResult<RefreshPlan>.Fail(FleetError.NotFound, "Plan not found.");
            }

            if (!string.Equals(cur.BankCode, b, StringComparison.OrdinalIgnoreCase) || cur.Year != year || cur.Quarter != quarter)
            {
                return FleetResult<RefreshPlan>.Fail(FleetError.Invalid, "A plan's bank, year and quarter cannot be changed. Create a new plan instead.");
            }

            next = cur with { Units = units, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), UpdatedBy = actor.Trim(), UpdatedUtc = time.GetUtcNow(), Revision = expectedRevision + 1 };
        }

        return await store.SavePlanAsync(next, expectedRevision, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<RefreshPlan>.Success(next),
            CaseStoreOutcome.Duplicate => FleetResult<RefreshPlan>.Fail(FleetError.Duplicate, "This bank already has a plan for that quarter. Update it instead."),
            CaseStoreOutcome.NotFound => FleetResult<RefreshPlan>.Fail(FleetError.NotFound, "Plan not found."),
            _ => FleetResult<RefreshPlan>.Fail(FleetError.Conflict, "The plan was changed by someone else. Reload and try again."),
        };
    }
}
