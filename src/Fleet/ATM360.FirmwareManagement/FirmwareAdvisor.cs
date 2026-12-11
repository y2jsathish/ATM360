using Atm360.AssetManagement;
using Atm360.Inventory;

namespace Atm360.FirmwareManagement;

public enum FirmwareFindingKind
{
    /// <summary>A newer approved release exists for this part.</summary>
    Outdated,

    /// <summary>The part runs a release that has been revoked. Highest priority.</summary>
    RunningRevoked,

    /// <summary>A newer approved release exists but the part is below its minimum starting version; an intermediate release is needed first.</summary>
    NeedsIntermediate,

    /// <summary>The part's firmware version was not reported, so nothing can be said.</summary>
    UnknownVersion,
}

public sealed record FirmwareFinding(FirmwareFindingKind Kind, Guid AssetId, string LogicalName, ComponentClass Class, string? Model, string? Installed, Guid? TargetImageId, string? TargetVersion, string Detail);

/// <summary>
/// Compares what the fleet runs with the approved catalogue. Pure and advisory: it says what could be updated and what must not stay. Doing an update is a separate,
/// approved operation (18I release management through Remote Operations); this never starts one.
/// </summary>
public static class FirmwareAdvisor
{
    public static IReadOnlyList<FirmwareFinding> Evaluate(IEnumerable<Asset> assets, IEnumerable<HardwareComponentRecord> hardware, IReadOnlyList<FirmwareImage> catalogue)
    {
        var byAsset = assets.Where(a => !AssetLifecycle.IsEnded(a.State)).ToDictionary(a => a.Id);
        var findings = new List<FirmwareFinding>();
        foreach (var c in hardware.Where(h => h.IsCurrent && byAsset.ContainsKey(h.AssetId)))
        {
            var vendor = byAsset[c.AssetId].Vendor;
            var candidates = catalogue.Where(i => i.Matches(vendor, c)).ToList();
            if (candidates.Count == 0)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(c.FirmwareVersion) || !InventorySummary.HasNumber(c.FirmwareVersion))
            {
                findings.Add(new(FirmwareFindingKind.UnknownVersion, c.AssetId, c.LogicalName, c.Class, c.Model, c.FirmwareVersion, null, null, "The part did not report a firmware version."));
                continue;
            }

            var revoked = candidates.FirstOrDefault(i => i.Status == ReleaseStatus.Revoked && InventorySummary.CompareVersions(i.FirmwareVersion, c.FirmwareVersion) == 0);
            if (revoked is not null)
            {
                findings.Add(new(FirmwareFindingKind.RunningRevoked, c.AssetId, c.LogicalName, c.Class, c.Model, c.FirmwareVersion, null, null, $"Release {revoked.FirmwareVersion} was revoked: {revoked.StatusReason}"));
            }

            var latest = candidates.Where(i => i.Status == ReleaseStatus.Approved).OrderByDescending(i => i.FirmwareVersion, Comparer<string>.Create(InventorySummary.CompareVersions)).FirstOrDefault();
            if (latest is null || InventorySummary.CompareVersions(latest.FirmwareVersion, c.FirmwareVersion) <= 0)
            {
                continue;
            }

            if (latest.MinCurrentVersion is { } min && InventorySummary.CompareVersions(c.FirmwareVersion, min) < 0)
            {
                findings.Add(new(FirmwareFindingKind.NeedsIntermediate, c.AssetId, c.LogicalName, c.Class, c.Model, c.FirmwareVersion, latest.Id, latest.FirmwareVersion, $"{latest.FirmwareVersion} needs at least {min} first."));
            }
            else
            {
                findings.Add(new(FirmwareFindingKind.Outdated, c.AssetId, c.LogicalName, c.Class, c.Model, c.FirmwareVersion, latest.Id, latest.FirmwareVersion, $"{latest.FirmwareVersion} is approved."));
            }
        }

        return findings;
    }
}
