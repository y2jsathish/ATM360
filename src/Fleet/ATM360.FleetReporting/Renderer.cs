using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Atm360.FleetReporting;

public static class ReportRenderer
{
    /// <summary>CSV with every field quoted. A field that starts with =, +, - or @ (or a tab or carriage return) gets a leading apostrophe so a spreadsheet does not run it as a formula.</summary>
    public static string ToCsv(ReportTable t)
    {
        var sb = new StringBuilder();
        AppendRow(sb, t.Columns);
        foreach (var r in t.Rows)
        {
            AppendRow(sb, r);
        }

        return sb.ToString();
    }

    public static string ToJson(ReportTable t) =>
        JsonSerializer.Serialize(new
        {
            reportId = t.ReportId,
            title = t.Title,
            generatedUtc = t.GeneratedUtc,
            truncated = t.Truncated,
            notes = t.Notes,
            columns = t.Columns,
            rows = t.Rows.Select(r => t.Columns.Select((c, i) => (c, v: i < r.Count ? r[i] : string.Empty)).ToDictionary(x => x.c, x => x.v)),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static string Render(ReportTable t, ReportFormat f) => f == ReportFormat.Json ? ToJson(t) : ToCsv(t);

    public static string ContentType(ReportFormat f) => f == ReportFormat.Json ? "application/json" : "text/csv";

    internal static string Safe(string? v)
    {
        var s = v ?? string.Empty;
        if (s.Length == 0 || s[0] is not ('=' or '+' or '-' or '@' or '\t' or '\r'))
        {
            return s;
        }

        // A plain signed number is not a formula.
        return s[0] is '-' or '+' && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? s : "'" + s;
    }

    private static void AppendRow(StringBuilder sb, IReadOnlyList<string> cells)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append('"').Append(Safe(cells[i]).Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }

        sb.Append("\r\n");
    }

    internal static string Cell(DateTimeOffset? d) => d?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) ?? string.Empty;

    internal static string Cell(double? d) => d?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty;

    internal static string Cell(int d) => d.ToString(CultureInfo.InvariantCulture);
}
