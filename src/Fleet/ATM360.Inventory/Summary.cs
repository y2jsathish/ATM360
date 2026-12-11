using System.Text.RegularExpressions;

namespace Atm360.Inventory;

public sealed record VersionCount(string Version, int Assets, double Percent);

public sealed record VersionSummary(SoftwareKind Kind, string Name, int Total, IReadOnlyList<VersionCount> Versions, IReadOnlyList<Guid> BehindMinimum);

public sealed record FirmwareGroup(ComponentClass Class, string? Manufacturer, string? Model, string? FirmwareVersion, int Components);

/// <summary>Numbers over current inventory. Pure; the caller supplies the records already limited to what the viewer may see.</summary>
public static partial class InventorySummary
{
    /// <summary>How many assets run each version of one software item, newest first, and (optionally) which assets are older than a minimum version.</summary>
    public static VersionSummary Versions(IEnumerable<SoftwareRecord> software, SoftwareKind kind, string name, string? minimumVersion = null)
    {
        var rows = software.Where(s => s.IsCurrent && s.Kind == kind && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var groups = rows.GroupBy(r => string.IsNullOrWhiteSpace(r.Version) ? "(unknown)" : r.Version!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new VersionCount(g.Key, g.Count(), rows.Count == 0 ? 0 : Math.Round(100.0 * g.Count() / rows.Count, 1)))
            .OrderByDescending(g => g.Version, Comparer<string>.Create(CompareVersions)).ToList();
        IReadOnlyList<Guid> behind = minimumVersion is null
            ? []
            : rows.Where(r => CompareVersions(r.Version, minimumVersion) < 0 && !string.IsNullOrWhiteSpace(r.Version)).Select(r => r.AssetId).Distinct().ToList();
        return new VersionSummary(kind, name, rows.Count, groups, behind);
    }

    public static IReadOnlyList<FirmwareGroup> Firmware(IEnumerable<HardwareComponentRecord> hardware) =>
        [.. hardware.Where(h => h.IsCurrent).GroupBy(h => (h.Class, Manufacturer: h.Manufacturer?.Trim().ToUpperInvariant(), Model: h.Model?.Trim().ToUpperInvariant(), Firmware: h.FirmwareVersion?.Trim()))
            .Select(g => new FirmwareGroup(g.Key.Class, g.First().Manufacturer, g.First().Model, g.First().FirmwareVersion, g.Count()))
            .OrderBy(g => g.Class).ThenBy(g => g.Manufacturer, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Model, StringComparer.OrdinalIgnoreCase).ThenByDescending(g => g.FirmwareVersion, Comparer<string?>.Create(CompareVersions))];

    /// <summary>Compares versions as runs of digits ("V1.02.B3" is 1, 2, 3). Missing trailing parts count as zero. Text with no digits sorts below text with digits.</summary>
    public static int CompareVersions(string? a, string? b)
    {
        var x = Parts(a);
        var y = Parts(b);
        if (x.Length == 0 || y.Length == 0)
        {
            var byLength = x.Length.CompareTo(y.Length);
            return byLength != 0 ? byLength : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0)
            {
                return c;
            }
        }

        return 0;
    }

    public static bool HasNumber(string? v) => Parts(v).Length > 0;

    private static long[] Parts(string? v) => string.IsNullOrWhiteSpace(v) ? [] : [.. Digits().Matches(v).Select(m => m.Length > 15 ? long.MaxValue : long.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture))];

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Digits();
}
