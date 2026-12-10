using System.Globalization;
using System.Text.RegularExpressions;

namespace Atm360.Agent.HostMonitor;

/// <summary>Text parsers with no I/O, so every one can be tested with captured samples.</summary>
public static partial class Parsers
{
    /// <summary>The "cpu" line of /proc/stat: total and idle jiffies (idle plus iowait).</summary>
    public static (ulong Total, ulong Idle)? ProcStat(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("cpu ", StringComparison.Ordinal))
            {
                continue;
            }

            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => ulong.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0).ToArray();
            if (p.Length < 4)
            {
                return null;
            }

            // user nice system idle iowait irq softirq steal: guest time is already inside user and nice
            var idle = p[3] + (p.Length > 4 ? p[4] : 0);
            var total = p.Take(8).Aggregate(0UL, (a, b) => a + b);
            return (total, idle);
        }

        return null;
    }

    /// <summary>MemTotal and MemAvailable of /proc/meminfo, in megabytes.</summary>
    public static (long TotalMb, long AvailableMb)? MemInfo(string text)
    {
        long? total = null, avail = null;
        foreach (var line in text.Split('\n'))
        {
            var m = MemLine().Match(line);
            if (!m.Success)
            {
                continue;
            }

            var kb = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (m.Groups[1].Value == "MemTotal")
            {
                total = kb / 1024;
            }
            else
            {
                avail = kb / 1024;
            }
        }

        return total is { } t && avail is { } a ? (t, a) : null;
    }

    /// <summary>PRETTY_NAME and VERSION_ID of /etc/os-release.</summary>
    public static (string Name, string? Version)? OsRelease(string text)
    {
        string? name = null, version = null;
        foreach (var line in text.Split('\n'))
        {
            var i = line.IndexOf('=', StringComparison.Ordinal);
            if (i <= 0)
            {
                continue;
            }

            var key = line[..i];
            var val = line[(i + 1)..].Trim().Trim('"');
            if (key == "NAME")
            {
                name = val;
            }
            else if (key == "VERSION_ID")
            {
                version = val;
            }
        }

        return name is null ? null : (name, version);
    }

    /// <summary>
    /// What Intel's MEInfo tool prints (for example "FW Version : 12.0.90.2097" and "Intel(R) AMT : Enabled"). Only lines it understands are used; a
    /// line that is missing leaves that field unknown. Output differs between tool versions, so this must be checked against the tool the bank uses.
    /// </summary>
    public static MeInfo MeInfoOutput(string text)
    {
        string? version = null;
        bool? present = null;
        string? provisioning = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var i = line.IndexOf(':', StringComparison.Ordinal);
            if (i <= 0)
            {
                continue;
            }

            var key = Squash(line[..i]);
            var val = line[(i + 1)..].Trim();
            switch (key)
            {
                case "fwversion" or "firmwareversion":
                    var m = Dotted().Match(val);
                    if (m.Success)
                    {
                        version = m.Value;
                    }

                    break;
                case "intelramt" or "intelamt" or "amt" or "intelamtstate" or "amtstate":
                    present = val.StartsWith("Enabled", StringComparison.OrdinalIgnoreCase) || val.StartsWith("Present", StringComparison.OrdinalIgnoreCase) ? true
                        : val.StartsWith("Disabled", StringComparison.OrdinalIgnoreCase) || val.StartsWith("Not Present", StringComparison.OrdinalIgnoreCase) || val.StartsWith("None", StringComparison.OrdinalIgnoreCase) ? false : present;
                    break;
                case "provisioningstate" or "amtprovisioningstate" or "intelramtprovisioningstate":
                    provisioning = val.StartsWith("Pre", StringComparison.OrdinalIgnoreCase) || val.StartsWith("Post", StringComparison.OrdinalIgnoreCase) || val.StartsWith("Provisioned", StringComparison.OrdinalIgnoreCase) ? "Provisioned"
                        : val.StartsWith("Not", StringComparison.OrdinalIgnoreCase) || val.StartsWith("Unprovisioned", StringComparison.OrdinalIgnoreCase) ? "NotProvisioned" : "Unknown";
                    break;
                default:
                    break;
            }
        }

        return new MeInfo(version, present, provisioning);
    }

    private static string Squash(string s) => new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    [GeneratedRegex(@"^(\w+):\s+(\d+)\s*kB", RegexOptions.CultureInvariant)]
    private static partial Regex MemLine();

    [GeneratedRegex(@"\d+(\.\d+){1,3}")]
    private static partial Regex Dotted();
}

public sealed record MeInfo(string? FirmwareVersion, bool? AmtPresent, string? Provisioning);
