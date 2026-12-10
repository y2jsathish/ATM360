using System.Text.RegularExpressions;

namespace Atm360.Agent.HostMonitor;

/// <summary>Compares version strings as runs of digits: "V1.02.B3" is [1, 2, 3], "12.0.90.2097" is [12, 0, 90, 2097]. Missing trailing parts count as zero.</summary>
public static partial class Versions
{
    public static bool HasNumber(string? v) => !string.IsNullOrWhiteSpace(v) && Digits().IsMatch(v);

    public static int[] Parts(string v) => [.. Digits().Matches(v).Select(m => m.Length > 9 ? int.MaxValue : int.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture))];

    /// <summary>Negative when <paramref name="a"/> is older, zero when equal, positive when newer; null when either has no number to compare.</summary>
    public static int? Compare(string? a, string? b)
    {
        if (!HasNumber(a) || !HasNumber(b))
        {
            return null;
        }

        var x = Parts(a!);
        var y = Parts(b!);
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

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Digits();
}
