using Atm360.AssetManagement;

namespace Atm360.Inventory;

/// <summary>Options under <c>FleetManagement:Inventory</c>. Off unless fleet management and this switch are both on.</summary>
public sealed class InventoryOptions
{
    public bool Enabled { get; set; }

    public int BatchSize { get; set; } = 500;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    public IEnumerable<string> Validate()
    {
        if (BatchSize is < 1 or > 5000)
        {
            yield return "FleetManagement:Inventory:BatchSize must be between 1 and 5000.";
        }

        if (Interval < TimeSpan.FromMinutes(1))
        {
            yield return "FleetManagement:Inventory:Interval must be at least one minute.";
        }
    }
}

public sealed class InventoryService(IInventoryStore store, IAssetStore assets)
{
    /// <summary>Applies one report. A report for an asset that does not exist or has ended is ignored (returns null). Returns the changes found.</summary>
    public async Task<IReadOnlyList<InventoryChange>?> IngestAsync(InventoryReport report, CancellationToken ct)
    {
        var asset = await assets.GetAsync(report.AssetId, ct);
        if (asset is null || AssetLifecycle.IsEnded(asset.State))
        {
            return null;
        }

        var hw = await store.HardwareAsync(report.AssetId, ct);
        var sw = await store.SoftwareAsync(report.AssetId, ct);
        var diff = InventoryDiffer.Apply(hw, sw, report);
        if (!ReferenceEquals(diff.Hardware, hw))
        {
            await store.SaveAsync(report.AssetId, diff, ct);
        }

        return diff.Changes;
    }

    /// <summary>Reads one batch from the source and applies it. Returns the last sequence read and the number of reports applied; the caller loops until the sequence stops moving.</summary>
    public async Task<(long LastSeq, int Applied)> SyncBatchAsync(IInventorySource source, long afterSeq, int take, CancellationToken ct)
    {
        var (reports, last) = await source.NextBatchAsync(afterSeq, take, ct);
        var applied = 0;
        foreach (var r in reports)
        {
            if (await IngestAsync(r, ct) is not null)
            {
                applied++;
            }
        }

        return (last, applied);
    }

    public Task<IReadOnlyList<HardwareComponentRecord>> HardwareAsync(Guid assetId, CancellationToken ct) => store.HardwareAsync(assetId, ct);

    public Task<IReadOnlyList<SoftwareRecord>> SoftwareAsync(Guid assetId, CancellationToken ct) => store.SoftwareAsync(assetId, ct);

    public Task<IReadOnlyList<InventoryChange>> ChangesAsync(Guid assetId, int take, CancellationToken ct) => store.ChangesAsync(assetId, Math.Clamp(take, 1, 500), ct);

    /// <summary>Version spread for one software item over the assets the caller can see (the filter is the query's scope).</summary>
    public async Task<VersionSummary> VersionsAsync(FleetScope scope, AssetQuery filter, SoftwareKind kind, string name, string? minimum, CancellationToken ct)
    {
        var ids = await VisibleAssetIdsAsync(scope, filter, ct);
        return InventorySummary.Versions(await store.SoftwareForAssetsAsync(ids, kind, name, ct), kind, name, minimum);
    }

    public async Task<IReadOnlyList<FirmwareGroup>> FirmwareAsync(FleetScope scope, AssetQuery filter, CancellationToken ct)
    {
        var ids = await VisibleAssetIdsAsync(scope, filter, ct);
        return InventorySummary.Firmware(await store.HardwareForAssetsAsync(ids, ct));
    }

    // Pages through the asset query so scope is applied by the asset store, then summarises only those ids.
    private async Task<List<Guid>> VisibleAssetIdsAsync(FleetScope scope, AssetQuery filter, CancellationToken ct)
    {
        var ids = new List<Guid>();
        long after = 0;
        while (true)
        {
            var rows = await assets.QueryAsync(filter with { AfterSeq = after }, scope, 1000, ct);
            ids.AddRange(rows.Where(a => !AssetLifecycle.IsEnded(a.State)).Select(a => a.Id));
            if (rows.Count < 1000)
            {
                return ids;
            }

            after = rows[^1].Seq;
        }
    }
}

/// <summary>Turns the platform's own device and host rows into an inventory report. Kept separate so the SQL source and the tests share one mapping.</summary>
public static class ReportBuilder
{
    public static InventoryReport Build(Guid assetId, DateTimeOffset capturedUtc, IEnumerable<ReportedComponent> components, string? osName, string? biosVendor, string? biosVersion, string? xfsManagerVersion, string? amtVersion, string? agentVersion)
    {
        var sw = new List<ReportedSoftware>();
        void Add(SoftwareKind k, string name, string? v)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                sw.Add(new ReportedSoftware(k, name, v.Trim()));
            }
        }

        Add(SoftwareKind.OperatingSystem, "OperatingSystem", osName);
        Add(SoftwareKind.Bios, string.IsNullOrWhiteSpace(biosVendor) ? "BIOS" : $"BIOS {biosVendor.Trim()}", biosVersion);
        Add(SoftwareKind.XfsManager, "XFS Manager", xfsManagerVersion);
        Add(SoftwareKind.ManagementEngine, "Management Engine", amtVersion);
        Add(SoftwareKind.Agent, "ATM360 Agent", agentVersion);
        return new InventoryReport(assetId, capturedUtc, [.. components], sw);
    }
}
