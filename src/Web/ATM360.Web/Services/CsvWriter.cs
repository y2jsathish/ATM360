using System.Globalization;
using System.Text;

namespace Atm360.Web.Services;

/// <summary>RFC 4180 CSV with spreadsheet formula-injection protection: cells that start with = + - @ or a control character are prefixed with an apostrophe.</summary>
public static class CsvWriter
{
    public static string Cell(object? v)
    {
        var s = v switch
        {
            null => string.Empty,
            DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? string.Empty,
        };
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' && v is string)
        {
            s = "'" + s;
        }

        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    public static string Build(IEnumerable<string> header, IEnumerable<IEnumerable<object?>> rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(',', header.Select(h => Cell(h)))).Append("\r\n");
        foreach (var r in rows)
        {
            sb.Append(string.Join(',', r.Select(Cell))).Append("\r\n");
        }

        return sb.ToString();
    }
}
