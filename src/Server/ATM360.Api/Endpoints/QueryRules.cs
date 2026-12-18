using Atm360.Api.Contracts;

namespace Atm360.Api.Endpoints;

/// <summary>Pure request rules shared by the fleet list endpoints, kept free of EF so they can be unit tested without a database.</summary>
public static class QueryRules
{
    /// <summary>
    /// Resolves 'sort' and 'dir' against an allow-list. A missing sort picks <paramref name="defaultField"/>. An unknown field or direction is an error,
    /// never silently ignored, so a typo cannot return a differently ordered page than the caller believes.
    /// </summary>
    public static bool TryParseSort(string? sort, string? dir, IReadOnlyCollection<string> allowed, string defaultField, out string field, out bool descending, out string? error)
    {
        error = null;
        descending = false;
        field = defaultField;
        if (!string.IsNullOrWhiteSpace(sort))
        {
            var match = allowed.FirstOrDefault(a => string.Equals(a, sort.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"'sort' must be one of: {string.Join(", ", allowed)}.";
                return false;
            }

            field = match;
        }

        if (string.IsNullOrWhiteSpace(dir))
        {
            return true;
        }

        switch (dir.Trim().ToLowerInvariant())
        {
            case "asc":
                return true;
            case "desc":
                descending = true;
                return true;
            default:
                error = "'dir' must be 'asc' or 'desc'.";
                return false;
        }
    }

    /// <summary>Fleet event cursor. Unlike the per-ATM cursor it carries the ATM id, because a sequence number is only unique within one ATM.</summary>
    public static string EncodeFleetCursor(DateTime occurredUtc, int atmId, long sequence) =>
        Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"F:{occurredUtc.Ticks}:{atmId}:{sequence}")).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static bool TryDecodeFleetCursor(string? cursor, out DateTime occurredUtc, out int atmId, out long sequence)
    {
        occurredUtc = default;
        atmId = 0;
        sequence = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 96)
        {
            return false;
        }

        try
        {
            var b64 = cursor.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            var parts = System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(b64)).Split(':');
            if (parts.Length != 4 || parts[0] != "F" || !long.TryParse(parts[1], out var ticks) || !int.TryParse(parts[2], out atmId) || !long.TryParse(parts[3], out sequence)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            {
                return false;
            }

            occurredUtc = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>'live', 'replayed' or empty/'all'. Replayed events are the agent's re-sends of buffered history and are kept distinguishable from live ones.</summary>
    public static bool TryParseOrigin(string? origin, out bool? replayed)
    {
        replayed = null;
        switch ((origin ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "":
            case "all":
                return true;
            case "live":
                replayed = false;
                return true;
            case "replayed":
                replayed = true;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Highest severity name among alert severities, for the device list. Null when there is none.</summary>
    public static string? SeverityName(byte? severity) => severity is null ? null : RefNames.SeverityLevel.Name(severity.Value);
}
