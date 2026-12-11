namespace Atm360.Inventory;

/// <summary>
/// Compares what is stored for one asset with what was just reported. Pure. A part that is no longer reported is marked removed, not deleted, so
/// history survives; if it comes back it is current again and the return is logged as an addition. Reports older than the stored data are ignored.
/// </summary>
public static class InventoryDiffer
{
    public static InventoryDiff Apply(IReadOnlyList<HardwareComponentRecord> storedHardware, IReadOnlyList<SoftwareRecord> storedSoftware, InventoryReport report)
    {
        var now = report.CapturedUtc;
        var changes = new List<InventoryChange>();
        var asset = report.AssetId;

        if (storedHardware.Count + storedSoftware.Count > 0 && Newest(storedHardware, storedSoftware) > now)
        {
            return new InventoryDiff(storedHardware, storedSoftware, changes);
        }

        // Hardware, keyed by class + logical name. A repeated key in one report keeps the first.
        var hw = storedHardware.ToDictionary(h => (h.Class, Key(h.LogicalName)));
        var seenHw = new HashSet<(ComponentClass, string)>();
        foreach (var c in report.Components)
        {
            var key = (c.Class, Key(c.LogicalName));
            if (!seenHw.Add(key))
            {
                continue;
            }

            if (!hw.TryGetValue(key, out var old))
            {
                hw[key] = new HardwareComponentRecord(asset, c.Class, c.LogicalName, c.Manufacturer, c.Model, c.SerialNumber, c.FirmwareVersion, now, now, null);
                changes.Add(new(asset, now, InventoryChangeType.ComponentAdded, Subject(c), null, c.SerialNumber));
                continue;
            }

            if (!old.IsCurrent)
            {
                changes.Add(new(asset, now, InventoryChangeType.ComponentAdded, Subject(c), null, c.SerialNumber));
            }

            if (Differs(old.SerialNumber, c.SerialNumber))
            {
                changes.Add(new(asset, now, InventoryChangeType.SerialChanged, Subject(c), old.SerialNumber, c.SerialNumber));
            }

            if (Differs(old.FirmwareVersion, c.FirmwareVersion))
            {
                changes.Add(new(asset, now, InventoryChangeType.FirmwareChanged, Subject(c), old.FirmwareVersion, c.FirmwareVersion));
            }

            hw[key] = old with { LogicalName = c.LogicalName, Manufacturer = Present(c.Manufacturer) ?? old.Manufacturer, Model = Present(c.Model) ?? old.Model, SerialNumber = Present(c.SerialNumber) ?? old.SerialNumber, FirmwareVersion = Present(c.FirmwareVersion) ?? old.FirmwareVersion, LastSeenUtc = now, RemovedUtc = null };
        }

        foreach (var (key, h) in hw.ToList())
        {
            if (!seenHw.Contains(key) && h.IsCurrent)
            {
                hw[key] = h with { RemovedUtc = now };
                changes.Add(new(asset, now, InventoryChangeType.ComponentRemoved, $"{h.Class} {h.LogicalName}", h.SerialNumber, null));
            }
        }

        var sw = storedSoftware.ToDictionary(s => (s.Kind, Key(s.Name)));
        var seenSw = new HashSet<(SoftwareKind, string)>();
        foreach (var s in report.Software)
        {
            var key = (s.Kind, Key(s.Name));
            if (!seenSw.Add(key))
            {
                continue;
            }

            if (!sw.TryGetValue(key, out var old))
            {
                sw[key] = new SoftwareRecord(asset, s.Kind, s.Name, s.Version, now, now, null);
                changes.Add(new(asset, now, InventoryChangeType.SoftwareAdded, $"{s.Kind} {s.Name}", null, s.Version));
                continue;
            }

            if (!old.IsCurrent)
            {
                changes.Add(new(asset, now, InventoryChangeType.SoftwareAdded, $"{s.Kind} {s.Name}", null, s.Version));
            }
            else if (Differs(old.Version, s.Version))
            {
                changes.Add(new(asset, now, InventoryChangeType.VersionChanged, $"{s.Kind} {s.Name}", old.Version, s.Version));
            }

            sw[key] = old with { Version = Present(s.Version) ?? old.Version, LastSeenUtc = now, RemovedUtc = null };
        }

        foreach (var (key, s) in sw.ToList())
        {
            if (!seenSw.Contains(key) && s.IsCurrent)
            {
                sw[key] = s with { RemovedUtc = now };
                changes.Add(new(asset, now, InventoryChangeType.SoftwareRemoved, $"{s.Kind} {s.Name}", s.Version, null));
            }
        }

        return new InventoryDiff([.. hw.Values.OrderBy(h => h.Class).ThenBy(h => h.LogicalName, StringComparer.OrdinalIgnoreCase)], [.. sw.Values.OrderBy(s => s.Kind).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)], changes);
    }

    private static DateTimeOffset Newest(IReadOnlyList<HardwareComponentRecord> h, IReadOnlyList<SoftwareRecord> s) =>
        h.Select(x => x.LastSeenUtc).Concat(s.Select(x => x.LastSeenUtc)).Max();

    /// <summary>A blank value in a report means the feed did not know it, so it never replaces what is already recorded.</summary>
    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string Key(string name) => name.Trim().ToUpperInvariant();

    private static string Subject(ReportedComponent c) => $"{c.Class} {c.LogicalName}";

    // A value that was not reported (null or blank) is "no information", not "changed to nothing".
    private static bool Differs(string? old, string? now) =>
        !string.IsNullOrWhiteSpace(now) && !string.Equals(old?.Trim(), now.Trim(), StringComparison.OrdinalIgnoreCase);
}
