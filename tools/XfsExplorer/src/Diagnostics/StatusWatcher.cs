using System.Text.Json;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>Compares two status reads and says what changed. Pure logic, so it is testable without a device.</summary>
public static class StatusChangeDetector
{
    private static readonly string[] Volatile = ["Utc", "Timestamp", "Local", "ElapsedMs"];

    /// <summary>Flat name/value view of a read: health, the Fields table and the scalar properties of the parsed JSON (time stamps left out).</summary>
    public static IReadOnlyDictionary<string, string> Flatten(StatusCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["health"] = capture.Health.ToString() };
        foreach (var (k, v) in capture.Fields)
        {
            map[k] = v;
        }

        if (!string.IsNullOrWhiteSpace(capture.ParsedJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(capture.ParsedJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    // a list at the root is the CDM cash unit list: one line per unit, so a count or state change shows up as a diff
                    var index = 0;
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var number = item.TryGetProperty("Number", out var n) ? n.ToString() : (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        map[$"unit{number}"] = string.Join(", ", new[] { "Type", "Currency", "Denomination", "Count", "VendorState", "State" }
                            .Where(name => item.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
                            .Select(name => $"{name}={item.GetProperty(name)}"));
                        index++;
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.Array)
                        {
                            var index = 0;
                            foreach (var item in p.Value.EnumerateArray())
                            {
                                map[$"{p.Name}[{index++}]"] = item.ValueKind == JsonValueKind.Object
                                    ? string.Join(", ", item.EnumerateObject().Where(q => q.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)).Select(q => $"{q.Name}={q.Value}"))
                                    : item.ToString();
                            }

                            continue;
                        }

                        if (p.Value.ValueKind == JsonValueKind.Object || Volatile.Any(v => p.Name.Contains(v, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        map[p.Name] = p.Value.ToString();
                    }
                }
            }
            catch (JsonException)
            {
                // an unparsable payload simply contributes nothing
            }
        }

        if (!capture.Success)
        {
            map["error"] = capture.ErrorText ?? $"result {capture.ResultCode}";
        }

        return map;
    }

    /// <summary>"name: before → after" for every value that differs (added and removed names included).</summary>
    public static IReadOnlyList<string> Diff(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var changes = new List<string>();
        foreach (var (k, v) in after)
        {
            if (!before.TryGetValue(k, out var old))
            {
                changes.Add($"{k}: (absent) → {v}");
            }
            else if (!string.Equals(old, v, StringComparison.Ordinal))
            {
                changes.Add($"{k}: {old} → {v}");
            }
        }

        changes.AddRange(before.Keys.Where(k => !after.ContainsKey(k)).Select(k => $"{k}: {before[k]} → (absent)"));
        return changes;
    }
}
